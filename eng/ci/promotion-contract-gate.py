#!/usr/bin/env python3
"""Structural gate over the release promotion contract.

WHAT THIS EXISTS TO CATCH
-------------------------
"Promotion" is only meaningful if the thing promoted was built somewhere else. A release
workflow that BUILDS the packages it later publishes has not promoted anything -- it has
produced and published in one motion, and the hashes, the SBOM and the provenance it emits
all describe bytes that only ever existed inside the run that shipped them. Nothing outside
that run can contradict it, which is another way of saying nothing can check it.

The contract these assertions bind:

  A1  The release workflow cannot rebuild what it publishes.
  A2  A separate producing workflow exists and is complete: it packs, hashes, generates an
      SBOM, and attests BOTH provenance and SBOM over the packages it just made.
  A3  Attestation happens in the producing workflow. The sole download exception is its
      verified internal build-to-finalizer handoff; release workflows never re-attest.
  A4  The admission job verifies hashes AND attestation AND version, refuses when no official
      build exists, and every consumer of the package set is gated behind it.
  A5  The draft-until-published ordering still holds.
  A6  There is exactly one canonical package artifact and no rival name to choose instead.
  A7  This gate's own workflow is triggered by edits to the workflows it asserts about.
  A8  Nothing rewrites the promoted bytes after they have been measured: the producing
      workflow signs BEFORE it hashes and attests, the release workflow signs nowhere at
      all, and the push is preceded by a provenance re-check.
  A9  The isolated finalizer follows the reviewed executable contract, and source/rehearsal
      execution receives no author-signing credentials.

WHAT IT CANNOT PROVE
--------------------
This is a graph and step-presence check. It proves the verification steps EXIST in the
admission job and that no consumer can reach the packages without passing through it. It does
not execute them, so it cannot prove the shell inside a verification step is itself correct.
That limit is stated rather than implied: a reader who mistakes this for a behavioural proof
would over-trust it, and an over-trusted gate is worse than an absent one.

EXIT CODES -- distinct on purpose.
  0  PASS    every assertion held
  1  FAIL    at least one assertion was violated (each is named)
  3  REFUSE  the workflows could not be read or parsed, so NOTHING was measured.
             REFUSE IS NOT A PASS. A gate that cannot see its subject must say so.
"""

import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import tempfile

try:
    import yaml
except ImportError:  # pragma: no cover - exercised only on a host without pyyaml
    print("::error::REFUSE: pyyaml is not available, so no workflow could be parsed.")
    sys.exit(3)

EXIT_PASS = 0
EXIT_FAIL = 1
EXIT_REFUSE = 3

# The one name any consumer may ask for. An OS suffix or a second name is what makes two
# candidate package sets nameable and therefore pickable.
CANONICAL_ARTIFACT = "packages"
# The single attested release asset, named exactly as the producing build writes it. Pinned here
# because an expression the release resolves at run time is the one thing a reviewer cannot check
# by eye, and a near-miss name attaches nothing at all.
ARCHIVE_ASSET = "excalibur-dispatch-v${{ needs.pre-release-validation.outputs.version }}-packages.zip"
# Members that must travel INSIDE the canonical artifact, wherever it is uploaded. The hash manifest
# and the receipt are computed on the runner, so leaving them there answers the divergence question
# only during the one run that cannot ask it; the archive is the single release asset, so a set that
# omits it leaves the release nothing to attach. Asserted of every uploader of the artifact rather
# than only the producer, because a re-upload that drops a member is indistinguishable downstream
# from a producer that never wrote one.
CANONICAL_MEMBERS = ("SHA256SUMS.txt", "build-receipt.json", ".zip")

RELEASE_WF = "release.yml"
OFFICIAL_WF = "official-build.yml"
REHEARSAL_WF = "release-rehearsal.yml"
ADMISSION_JOB = "build-packages"
PUBLISH_JOB = "publish-nuget"

SHIPPING_FILTER = "ShippingOnly.slnf"

RE_DOTNET_PACK = re.compile(r"\bdotnet\s+pack\b")
RE_BUILD_SHIPPING = re.compile(r"\bdotnet\s+build\b[^\n]*" + re.escape(SHIPPING_FILTER))
RE_SHA_VERIFY = re.compile(r"\bsha256sum\s+(-c|--check)\b")
RE_SHA_PRODUCE = re.compile(r"\bsha256sum\b")
RE_ATTEST_VERIFY = re.compile(r"\bgh\s+attestation\s+verify\b")
# --repo proves the bytes were attested by SOMETHING in this repository. It does not say WHICH
# workflow attested them, so any workflow holding id-token: write can mint an attestation that
# a --repo-only check accepts. Pinning the signer to the producing workflow is what makes the
# verification name the official build rather than the repository.
RE_SIGNER_PINNED = re.compile(r"--signer-workflow[=\s]")
# `dotnet nuget sign` rewrites a .nupkg IN PLACE, so WHERE it runs decides whether every
# measurement taken of a package describes the package that ships.
RE_NUGET_SIGN = re.compile(r"\bdotnet\s+nuget\s+sign\b")
RE_NUGET_PUSH = re.compile(r"\bdotnet\s+nuget\s+push\b")
RE_SBOM_TOOL = re.compile(r"cyclonedx|\bsbom\b", re.I)
RE_VERSION_WORD = re.compile(r"version", re.I)
RE_MISMATCH = re.compile(r"mismatch|does not match|!=|-ne\b|differs", re.I)
RE_REFUSE = re.compile(r"REFUSE")
RE_RIVAL_NAME = re.compile(r"^packages[-_.]")


class Problem:
    """One violated assertion. The id is load-bearing: the self-test asserts on it, so a
    mutation cannot be reported as 'some failure' and pass for a proof of non-vacuity."""

    def __init__(self, assertion, message):
        self.assertion = assertion
        self.message = message

    def __str__(self):
        return f"FAIL [{self.assertion}] {self.message}"

    # unittest renders a list of these on failure. Without a repr it prints object addresses,
    # which is what a real CI failure printed: two findings, neither of them readable.
    __repr__ = __str__

    def __eq__(self, other):
        return (isinstance(other, Problem)
                and (self.assertion, self.message) == (other.assertion, other.message))

    def __hash__(self):
        return hash((self.assertion, self.message))


# ----------------------------------------------------------------------- parsing helpers

def load_workflows(directory):
    """Parse every workflow in the directory. Returns (workflows, refusal_message)."""
    if not os.path.isdir(directory):
        return None, f"workflow directory '{directory}' does not exist"
    found = {}
    for entry in sorted(os.listdir(directory)):
        if not entry.endswith((".yml", ".yaml")):
            continue
        path = os.path.join(directory, entry)
        try:
            with open(path, encoding="utf-8") as handle:
                doc = yaml.safe_load(handle.read())
        except Exception as exc:  # a workflow we cannot parse is unmeasured, not clean
            return None, f"could not parse '{entry}': {exc}"
        if isinstance(doc, dict):
            found[entry] = doc
    if not found:
        return None, f"no workflows parsed under '{directory}'; an empty set passes vacuously"
    return found, None


def jobs_of(workflow):
    jobs = (workflow or {}).get("jobs")
    return jobs if isinstance(jobs, dict) else {}


def steps_of(job):
    steps = (job or {}).get("steps")
    return [s for s in steps if isinstance(s, dict)] if isinstance(steps, list) else []


def step_run(step):
    return str(step.get("run") or "")


def step_uses(step):
    return str(step.get("uses") or "")


def step_with(step):
    with_block = step.get("with")
    return with_block if isinstance(with_block, dict) else {}


def job_text(job):
    """Every `run:` body in a job, concatenated. Used for presence checks only."""
    return "\n".join(step_run(s) for s in steps_of(job))


def needs_of(job):
    needs = (job or {}).get("needs") or []
    if isinstance(needs, str):
        return [needs]
    return [str(n) for n in needs] if isinstance(needs, list) else []


def transitive_needs(jobs, job_name, seen=None):
    seen = seen if seen is not None else set()
    for parent in needs_of(jobs.get(job_name)):
        if parent in seen:
            continue
        seen.add(parent)
        transitive_needs(jobs, parent, seen)
    return seen


def uploads_artifact(job, name):
    return [s for s in steps_of(job)
            if "upload-artifact" in step_uses(s) and str(step_with(s).get("name") or "") == name]


def downloads_artifact(job, name):
    return [s for s in steps_of(job)
            if "download-artifact" in step_uses(s) and str(step_with(s).get("name") or "") == name]


def any_download(job):
    return [s for s in steps_of(job) if "download-artifact" in step_uses(s)] or \
           [s for s in steps_of(job) if "gh run download" in step_run(s)]


def attest_steps(job):
    return [s for s in steps_of(job) if "attest-" in step_uses(s)]


def upload_paths(step):
    return str(step_with(step).get("path") or "")


def triggers_of(workflow):
    """`on:` is YAML 1.1 truth, so safe_load hands it back under the boolean key True."""
    for key in ("on", True, "True"):
        if key in (workflow or {}):
            block = workflow[key]
            if isinstance(block, dict):
                return block
    return {}


# --------------------------------------------------------------------------- assertions

def check(workflows):
    """Return the list of violated assertions. Empty list == the contract holds."""
    problems = []
    release = workflows.get(RELEASE_WF)
    official = workflows.get(OFFICIAL_WF)
    split_source = jobs_of(official).get("build-packages")
    split_final = jobs_of(official).get("packages")
    split = split_source is not None and split_final is not None
    if split:
        problems.extend(check_signing_isolation(official, release))

    # -- A1: the release workflow cannot rebuild what it publishes -----------------------
    if not release:
        problems.append(Problem("A1", f"{RELEASE_WF} is missing; the release graph cannot be checked"))
        admission = None
    else:
        admission = jobs_of(release).get(ADMISSION_JOB)
        if not admission:
            problems.append(Problem("A1", f"{RELEASE_WF} has no '{ADMISSION_JOB}' job"))
        else:
            for step in steps_of(admission):
                run = step_run(step)
                if RE_DOTNET_PACK.search(run):
                    problems.append(Problem(
                        "A1",
                        f"'{ADMISSION_JOB}' runs `dotnet pack`; the release workflow would be "
                        "publishing an artifact it made itself, which is production, not promotion"))
                    break
            for step in steps_of(admission):
                if RE_BUILD_SHIPPING.search(step_run(step)):
                    problems.append(Problem(
                        "A1",
                        f"'{ADMISSION_JOB}' builds {SHIPPING_FILTER}; the shipping set must arrive "
                        "from the producing workflow, never be rebuilt here"))
                    break

    # The two checks above are keyed to a job NAME, and a name is not the property. A rival producer
    # in any OTHER job of the release workflow would satisfy both while re-creating the exact defect,
    # so the general form is asserted separately: ORIGINATING the bytes is what disqualifies a job.
    # Packing without uploading is deliberately permitted -- a validation pack nothing can download
    # is a set nothing can promote.
    if release:
        for job_name, job in jobs_of(release).items():
            if uploads_artifact(job, CANONICAL_ARTIFACT) and not any_download(job):
                problems.append(Problem(
                    "A1",
                    f"{RELEASE_WF} job '{job_name}' uploads '{CANONICAL_ARTIFACT}' without "
                    "downloading it first, so the release workflow ORIGINATES the package set it "
                    "publishes; re-uploading a verified download is promotion, minting one is not"))

    # -- A2: the producer exists and is complete -----------------------------------------
    producer = None
    if not official:
        problems.append(Problem(
            "A2",
            f"{OFFICIAL_WF} does not exist; there is no build to promote FROM, so every "
            "downstream verification would be checking an artifact against itself"))
    else:
        for name, job in jobs_of(official).items():
            if uploads_artifact(job, CANONICAL_ARTIFACT) and (not any_download(job) or (split and name == "packages")):
                producer = (name, job)
                break
        if not producer:
            problems.append(Problem(
                "A2",
                f"{OFFICIAL_WF} has no job that packs and uploads the '{CANONICAL_ARTIFACT}' "
                "artifact without first downloading it"))
        else:
            pname, pjob = producer
            text = job_text(pjob)
            build_text = job_text(split_source) if split else text
            if not RE_DOTNET_PACK.search(build_text):
                problems.append(Problem("A2", f"producer job '{pname}' never runs `dotnet pack`"))
            if not RE_SHA_PRODUCE.search(text):
                problems.append(Problem(
                    "A2",
                    f"producer job '{pname}' records no hash manifest; without one, "
                    "'the same packages' is an assertion nobody can check after the fact"))
            if not RE_SBOM_TOOL.search(build_text):
                problems.append(Problem("A2", f"producer job '{pname}' generates no SBOM"))
            uses = " ".join(step_uses(s) for s in steps_of(pjob))
            if "attest-build-provenance" not in uses:
                problems.append(Problem("A2", f"producer job '{pname}' does not attest build provenance"))
            if "attest-sbom" not in uses:
                problems.append(Problem(
                    "A2",
                    f"producer job '{pname}' does not attest the SBOM; a consumer could then read a "
                    "dependency list but not establish that it is THAT package's list"))
            paths = " ".join(upload_paths(s) for s in uploads_artifact(pjob, CANONICAL_ARTIFACT))
            # The archive travels in the artifact or the release has nothing to attach: it is the
            # single asset, and it exists only because it was packed and attested here.
            for required in CANONICAL_MEMBERS:
                if required not in paths:
                    problems.append(Problem(
                        "A2",
                        f"the '{CANONICAL_ARTIFACT}' artifact does not carry {required}; computed on "
                        "the runner and left there, it answers the divergence question only during "
                        "the one run that cannot ask it"))

    # A RE-UPLOAD of the artifact must carry what the producer put in it. The release workflow
    # re-publishes the admitted set under the same name so each later job resolves it once, in one
    # checked place, rather than four times uncompiled -- and every later job then reads the
    # RE-UPLOAD, never the producer's. A member dropped here is therefore absent for the whole rest
    # of the release while the producer's own artifact is complete, which is the shape that cost a
    # release: the attachment step failed on a missing archive and blamed the attachment.
    #
    # The same-members property was previously asserted only by a comment beside the re-upload
    # ("same name, same path lines as the official build uploaded"). A member added to one list and
    # not the other satisfies that comment and breaks the release.
    if release:
        for job_name, job in jobs_of(release).items():
            for step in uploads_artifact(job, CANONICAL_ARTIFACT):
                paths = upload_paths(step)
                for required in CANONICAL_MEMBERS:
                    if required not in paths:
                        problems.append(Problem(
                            "A2",
                            f"{RELEASE_WF} job '{job_name}' re-uploads '{CANONICAL_ARTIFACT}' "
                            f"without {required}; every later job in the release reads THIS copy, "
                            "so a member dropped here is absent from the release even though the "
                            "producing build carried it"))

    # "Sole producer" is a COUNT, not an existence check. A complete, correct official build proves
    # nothing about promotion if a second workflow can also mint a set called 'packages' -- a
    # consumer would then have two origins and no rule for choosing between them.
    originators = [(wf_name, job_name)
                   for wf_name, workflow in workflows.items()
                   for job_name, job in jobs_of(workflow).items()
                   if uploads_artifact(job, CANONICAL_ARTIFACT) and (not any_download(job) or
                       (split and wf_name == OFFICIAL_WF and job_name == "packages"))]
    if len(originators) > 1:
        where = ", ".join(f"{w} job '{j}'" for w, j in originators)
        problems.append(Problem(
            "A2",
            f"'{CANONICAL_ARTIFACT}' is originated in {len(originators)} places ({where}); exactly "
            "one workflow may mint the package set or promotion has no single origin to promote from"))
    elif originators and originators[0][0] != OFFICIAL_WF:
        problems.append(Problem(
            "A2",
            f"'{CANONICAL_ARTIFACT}' is originated by {originators[0][0]} job "
            f"'{originators[0][1]}' rather than by {OFFICIAL_WF}"))

    # -- A3: attestation only where the bytes were made ----------------------------------
    for wf_name, workflow in workflows.items():
        for job_name, job in jobs_of(workflow).items():
            if attest_steps(job) and any_download(job) and not (split and wf_name == OFFICIAL_WF and job_name == "packages"):
                problems.append(Problem(
                    "A3",
                    f"{wf_name} job '{job_name}' attests an artifact it DOWNLOADED; that is "
                    "provenance describing a journey rather than an origin"))
    if release:
        for job_name, job in jobs_of(release).items():
            if attest_steps(job):
                problems.append(Problem(
                    "A3",
                    f"{RELEASE_WF} job '{job_name}' mints an attestation; the release workflow "
                    "consumes a build it did not make and must not be able to vouch for it"))

    # -- A4: admission verifies, refuses, and gates every consumer -----------------------
    if admission:
        text = job_text(admission)
        cross_run = [s for s in downloads_artifact(admission, CANONICAL_ARTIFACT)
                     if {"run-id", "run_id", "github-token"} & set(step_with(s))]
        if not cross_run and "gh run download" not in text:
            problems.append(Problem(
                "A4",
                f"'{ADMISSION_JOB}' does not download '{CANONICAL_ARTIFACT}' from another run; "
                "an intra-run download would re-admit this workflow's own output"))
        if not RE_SHA_VERIFY.search(text):
            problems.append(Problem("A4", f"'{ADMISSION_JOB}' never runs `sha256sum -c`; the hash manifest is carried but not checked"))
        if not RE_ATTEST_VERIFY.search(text):
            problems.append(Problem("A4", f"'{ADMISSION_JOB}' never runs `gh attestation verify`; the attestation is present but unexamined"))
        elif not RE_SIGNER_PINNED.search(text):
            problems.append(Problem(
                "A4",
                f"'{ADMISSION_JOB}' verifies the attestation without --signer-workflow; it establishes "
                f"that the bytes were attested by something in this repository, not that '{OFFICIAL_WF}' "
                "attested them, so any workflow with id-token: write would satisfy it"))
        if not any(RE_VERSION_WORD.search(step_run(s)) and RE_MISMATCH.search(step_run(s))
                   for s in steps_of(admission)):
            problems.append(Problem(
                "A4",
                f"'{ADMISSION_JOB}' has no step comparing the embedded version with a failure "
                "branch; a correctly-hashed, correctly-attested build of the WRONG version would pass"))
        if not RE_REFUSE.search(text):
            problems.append(Problem(
                "A4",
                f"'{ADMISSION_JOB}' has no REFUSE path; when no successful official build exists "
                "for the commit it must say so, not fall through"))

    if release:
        jobs = jobs_of(release)
        for job_name, job in jobs.items():
            if job_name == ADMISSION_JOB:
                continue
            if downloads_artifact(job, CANONICAL_ARTIFACT):
                if ADMISSION_JOB not in transitive_needs(jobs, job_name):
                    problems.append(Problem(
                        "A4",
                        f"{RELEASE_WF} job '{job_name}' consumes '{CANONICAL_ARTIFACT}' without "
                        f"'{ADMISSION_JOB}' in its transitive needs; it would run against an "
                        "unadmitted artifact"))

    # -- A5: draft until published --------------------------------------------------------
    if release:
        jobs = jobs_of(release)
        create = jobs.get("create-release")
        if not create:
            problems.append(Problem("A5", "create-release job is missing"))
        else:
            rel = [s for s in steps_of(create) if "action-gh-release" in step_uses(s)]
            if not rel:
                problems.append(Problem("A5", "create-release has no action-gh-release step"))
            elif step_with(rel[0]).get("draft") is not True:
                problems.append(Problem(
                    "A5",
                    f"create-release publishes with draft={step_with(rel[0]).get('draft')!r}; it must "
                    "be True so the release is not announced before the packages are on the feed"))
        fin = jobs.get("finalize-release")
        if not fin:
            problems.append(Problem("A5", "finalize-release job is missing; nothing would publish the draft"))
        else:
            if "publish-nuget" not in needs_of(fin):
                problems.append(Problem("A5", f"finalize-release does not depend on publish-nuget (needs={needs_of(fin)})"))
            cond = str(fin.get("if") or "")
            if "publish-nuget.result" not in cond or "success" not in cond:
                problems.append(Problem(
                    "A5",
                    f"finalize-release condition {cond!r} does not require publish-nuget to have "
                    "SUCCEEDED; it could publish a release whose packages failed to upload"))
            if "always()" in cond:
                problems.append(Problem("A5", "finalize-release uses always(); a failed publish must leave the release a draft"))

    # -- A6: one canonical artifact, no rival --------------------------------------------
    for wf_name, workflow in workflows.items():
        for job_name, job in jobs_of(workflow).items():
            for step in steps_of(job):
                if "upload-artifact" not in step_uses(step):
                    continue
                name = str(step_with(step).get("name") or "")
                internal = (split and wf_name == OFFICIAL_WF and job_name == "build-packages" and
                            name == "official-build-handoff-${{ github.run_id }}-${{ github.run_attempt }}" and
                            step.get("id") == "handoff")
                if ".nupkg" in upload_paths(step) and name != CANONICAL_ARTIFACT and not internal:
                    problems.append(Problem(
                        "A6",
                        f"{wf_name} job '{job_name}' uploads .nupkg under the name '{name}'; a second "
                        "nameable package set is a rival any consumer could pick instead"))
                elif RE_RIVAL_NAME.match(name):
                    problems.append(Problem(
                        "A6",
                        f"{wf_name} job '{job_name}' uploads '{name}'; a suffixed package artifact "
                        "makes two candidate sets nameable and therefore pickable"))
            for step in steps_of(job):
                if "download-artifact" not in step_uses(step):
                    continue
                name = str(step_with(step).get("name") or "")
                if RE_RIVAL_NAME.match(name):
                    problems.append(Problem(
                        "A6",
                        f"{wf_name} job '{job_name}' downloads '{name}' rather than the canonical "
                        f"'{CANONICAL_ARTIFACT}'"))

    # -- A7: this gate's workflow fires on the workflows it asserts about ------------------
    rehearsal = workflows.get(REHEARSAL_WF)
    if rehearsal:
        if "NUGET_SIGNING_CERT" in str(rehearsal):
            problems.append(Problem("A9", "rehearsal must not reference author-signing credentials"))
        trig = triggers_of(rehearsal)
        for event in ("push", "pull_request"):
            block = trig.get(event)
            paths = (block or {}).get("paths") if isinstance(block, dict) else None
            paths = [str(p) for p in paths] if isinstance(paths, list) else []
            for required in (RELEASE_WF, OFFICIAL_WF):
                if not any(required in p for p in paths):
                    problems.append(Problem(
                        "A7",
                        f"{REHEARSAL_WF} '{event}' paths do not include {required}; the one edit "
                        "these assertions exist to catch is the edit that would not trigger them"))

    # -- A8: nothing rewrites the promoted bytes after they are measured -----------------
    #
    # A signature is not metadata sitting beside a package -- it becomes an entry in the
    # archive, so applying one CHANGES THE FILE. Every statement this pipeline makes about a
    # package is a statement about bytes: the hash manifest, the provenance attestation, and
    # the install test performed against a staging feed. Sign after those and all three
    # describe a file that no longer exists, while the pipeline goes on reporting that these
    # bytes were validated -- a claim false of every byte a consumer receives, on every
    # release that signs.
    #
    # The property is ORDER, so it is asserted as order rather than as presence. Signed at the
    # origin before the manifest, exactly one artifact exists from pack through push.
    if release:
        for job_name, job in jobs_of(release).items():
            for step in steps_of(job):
                if RE_NUGET_SIGN.search(step_run(step)):
                    problems.append(Problem(
                        "A8",
                        f"{RELEASE_WF} job '{job_name}' runs `dotnet nuget sign`, which rewrites "
                        "the promoted packages in place; what it published would not be what was "
                        "hashed, attested and install-tested, and the release would report bytes "
                        "as validated that no consumer will ever receive"))
                    break

    if producer:
        pname, pjob = producer
        psteps = steps_of(pjob)
        sign_at = next((i for i, st in enumerate(psteps) if RE_NUGET_SIGN.search(step_run(st))), None)
        hash_at = next((i for i, st in enumerate(psteps) if RE_SHA_PRODUCE.search(step_run(st))), None)
        if sign_at is None:
            problems.append(Problem(
                "A8",
                f"producer job '{pname}' never runs `dotnet nuget sign`; with no signing step at "
                "the origin, the only remaining place to sign is downstream of every measurement "
                "-- which is precisely the defect this assertion exists to prevent"))
        elif hash_at is not None and sign_at > hash_at:
            problems.append(Problem(
                "A8",
                f"producer job '{pname}' signs at step {sign_at} but hashes at step {hash_at}; the "
                "manifest and the attestation would then describe the UNSIGNED bytes, so every "
                "downstream check would be verifying a file that no longer exists"))

    # The last thing before the irreversible act must be the one check a substitution cannot
    # simply rewrite. SHA256SUMS.txt travels INSIDE the artifact, so re-running it downstream
    # proves only self-consistency -- anything that replaced the packages replaced the manifest
    # with them. The attestation was minted at the origin and does not travel with the bytes.
    if release:
        publisher = jobs_of(release).get(PUBLISH_JOB)
        if publisher:
            qsteps = steps_of(publisher)
            push_at = next((i for i, st in enumerate(qsteps) if RE_NUGET_PUSH.search(step_run(st))), None)
            verify_at = next((i for i, st in enumerate(qsteps) if RE_ATTEST_VERIFY.search(step_run(st))), None)
            if (push_at is not None and verify_at is not None
                    and not RE_SIGNER_PINNED.search(step_run(qsteps[verify_at]))):
                problems.append(Problem(
                    "A8",
                    f"'{PUBLISH_JOB}' re-verifies provenance without --signer-workflow; the one "
                    "statement here that did not travel with the bytes is then pinned to the "
                    "repository rather than to the workflow that produced them"))
            if push_at is not None and verify_at is None:
                problems.append(Problem(
                    "A8",
                    f"'{PUBLISH_JOB}' pushes without re-verifying provenance first; between "
                    "admission and the push the set crosses an artifact store where it is "
                    "identified by NAME rather than by content, and the attestation is the only "
                    "statement here that did not travel with the bytes"))
            elif push_at is not None and verify_at > push_at:
                problems.append(Problem(
                    "A8",
                    f"'{PUBLISH_JOB}' re-verifies provenance at step {verify_at}, after the push "
                    f"at step {push_at}; a registry version is immutable, so a check that runs "
                    "after the push cannot stop anything"))

    problems.extend(check_sbom_binding(workflows))
    return problems


def check_sbom_binding(workflows):
    """A10 is structural wiring, backed separately by executable tamper and policy controls."""
    problems = []
    def require(condition, message):
        if not condition: problems.append(Problem("A10", message))
    official = workflows.get(OFFICIAL_WF, {})
    producers = [job for job in jobs_of(official).values()
                 if any("attest-build-provenance" in step_uses(step) for step in steps_of(job))]
    require(bool(producers), "SBOM raw-byte provenance producer missing")
    for producer in producers:
        for step in steps_of(producer):
            if "attest-build-provenance" in step_uses(step):
                paths = [part.strip() for part in str(step_with(step).get("subject-path", "")).splitlines() if part.strip()]
                # The archive joins the packages and the BOM as a provenance subject. It is the ONE
                # file a consumer downloads, so it must be signed by the producing build rather
                # than assembled downstream and asserted about: that is what makes "this is the
                # complete package set" checkable by a consumer instead of a claim by whichever
                # job happened to zip it.
                require(paths == ["packages/*.nupkg", "packages/*.zip", "sbom/bom.json"],
                        "raw BOM, exact package glob and the single release archive must share origin provenance")
    release = workflows.get(RELEASE_WF, {})
    jobs = jobs_of(release)
    outputs = jobs.get(ADMISSION_JOB, {}).get("outputs", {})
    for name in ("run_id", "run_attempt", "source_sha"):
        require(outputs.get("official_" + name) == "${{ steps.official.outputs." + name + " }}",
                "trusted selected official identity output missing: " + name)
    for job_name, step_name, package_path, source in (
        (ADMISSION_JOB, "Verify exact SBOM attestation binding", "packages", "steps.official.outputs."),
        ("create-release", "Reverify exact SBOM binding before release assets", "all-packages", "needs.build-packages.outputs.official_")):
        job = jobs.get(job_name, {})
        checks = [step for step in steps_of(job) if step.get("name") == step_name]
        require(len(checks) == 1, "one mandatory SBOM binding step required in " + job_name)
        if len(checks) != 1: continue
        step = checks[0]
        require(not step.get("if") and not step.get("continue-on-error"), "SBOM binding cannot be conditional or softened")
        require(step.get("shell") == "bash" and step.get("timeout-minutes") == 10, "SBOM verifier must be bounded Linux Bash")
        body = step_run(step)
        require("python3 eng/ci/verify-sbom-binding.py" in body and
                all(token in body for token in ("--packages " + package_path, "--bom sbom/bom.json", "--repo", "--sha", "--run", "--attempt", "--evidence")),
                "complete production-owned SBOM verifier invocation missing")
        environment = step.get("env", {})
        for variable, name in (("EXPECTED_RUN_ID", "run_id"), ("EXPECTED_RUN_ATTEMPT", "run_attempt"), ("EXPECTED_SOURCE_SHA", "source_sha")):
            require(environment.get(variable) == "${{ " + source + name + " }}", "SBOM identity must come from trusted workflow selection: " + variable)
        all_steps = steps_of(job)
        position = all_steps.index(step)
        consumers = [index for index, candidate in enumerate(all_steps)
                     if (step_with(candidate).get("name") == "release-cyclonedx-sbom" and "upload-artifact" in step_uses(candidate))
                     or "action-gh-release" in step_uses(candidate)]
        require(bool(consumers) and all(position < consumer for consumer in consumers), "SBOM check must precede every BOM consumer")
        for consumer in consumers:
            target = all_steps[consumer]
            values = step_with(target)
            if 'upload-artifact' in step_uses(target):
                require(values.get('path') == 'sbom/bom.json', 'SBOM reupload must contain only the verified raw file')
            else:
                assets = [line.strip() for line in str(values.get('files', '')).splitlines() if line.strip()]
                # TWO exact names, no globs at all. A glob is how an unattested file gets attached,
                # which is the whole point of this assertion -- and the previous package glob was
                # also unshippable: one asset is one content-creating request, so a 200-package set
                # attached file by file exceeds the published ceiling and the release never lands.
                require(assets == [package_path + '/' + ARCHIVE_ASSET, 'sbom/bom.json'],
                        'Release attachments must be exactly the attested archive and the verified raw BOM, never globs')
                # The action treats an unmatched name as a WARNING by default and succeeds anyway,
                # so a release could be created, announced and finalized carrying no packages at
                # all, green the whole way. Naming the asset exactly is what makes a version
                # disagreement visible here, and this is what makes it fatal instead of silent.
                require(values.get('fail_on_unmatched_files') is True,
                        'release attachment must fail on an unmatched name, never warn and ship an empty release')
    return problems


def finalizer_contract():
    """The reviewed privileged-finalizer contract.

    A function rather than an inline read so a test can substitute it and re-pin the digest to a
    mutated job. That substitution is what makes the other assertions in this family provable: with
    the pin matching, each mutation must still be caught BY THE ASSERTION IT VIOLATES, instead of
    every arm going red on the digest and proving nothing about itself."""
    return json.loads(Path(__file__).with_name("official-finalizer-contract.json").read_text(encoding="utf-8"))


def check_signing_isolation(official, release=None):
    """One explicit intra-workflow handoff; downloaded inputs are data, never tools."""
    problems = []
    def require(ok, message):
        if not ok:
            problems.append(Problem("A9", message))
    source = jobs_of(official)["build-packages"]
    final = jobs_of(official)["packages"]
    # Deliberate executable allowlist. Updating this contract is a reviewed change,
    # never something CI regenerates to make a changed privileged job pass.
    contract = {}
    try:
        contract = finalizer_contract()
        executable = {"job": final, "workflow_env": official.get("env", {}),
                      "workflow_defaults": official.get("defaults", {})}
        digest = hashlib.sha256(json.dumps(executable, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
        require(contract.get("schema") == 1 and digest == contract.get("sha256"), "privileged executable contract changed; independent review and explicit contract update required")
    except (OSError, ValueError) as exc:
        require(False, f"cannot read privileged executable contract: {exc}")
    # THE PRIVILEGED JOB HAS NO CHECKOUT, AND THAT IS THE POINT: its inputs are downloaded
    # artifacts, which are DATA, never tools. The reviewed digest above pins this job's YAML, so
    # inline code is covered by it -- a script read from the working tree is unpinned executable
    # content running with signing credentials and attestation authority in scope. Measured: a step
    # here invoked a repository script and the job died with "No such file or directory", which is
    # the loud version. The quiet version is somebody adding a checkout to make it work.
    require(not any("checkout" in step_uses(step) for step in steps_of(final)),
            "the privileged finalizer must not check the repository out; its inputs are data, not tools")
    for step in steps_of(final):
        body = step_run(step)
        if re.search(r"(^|[\s\"'(])\.?/?eng/", body):
            require(False, "privileged finalizer step '" + str(step.get("name"))
                    + "' invokes a repository path; with no checkout there is no such file, and with "
                      "one it would be unpinned code holding the signing credentials")
    require(official.get("permissions") == {}, "official workflow must deny inherited authority")
    # The workflow env is INHERITED by the privileged job, so a shell hook planted here executes
    # inside it with the signing credentials. Pinned, because the digest was the only thing standing
    # here and a digest mismatch does not tell a reader which key appeared.
    require(official.get("env") == contract.get("workflow_env"),
            "inherited workflow environment must be exactly the reviewed set")
    require(source.get("permissions") == {"contents": "read"}, "source execution must have read-only permissions")
    require(source.get("if") == contract.get("source_if"), "official source must restrict dispatch refs")
    require("secrets." not in str(source), "source execution must not reference secrets")
    require(not any(step.get("continue-on-error") for step in steps_of(source)),
            "source steps cannot soften failure")
    require(not attest_steps(source), "source execution must not attest")
    require(needs_of(final) == ["build-packages"], "finalizer must require successful source build")
    require(not final.get("continue-on-error"), "finalizer cannot soften its own failure")
    # THE TWO RUN CONDITIONS, PINNED AS EXACT STRINGS AND NOWHERE ELSE.
    #
    # This was a blanket ban on any `if` on the finaliser. That ban was not a proxy for the
    # requirement, it WAS the requirement by construction: with no condition of its own, the
    # finaliser's reachability was DERIVED from the source's condition, and that one string was
    # pinned. One predicate, one check. Giving the finaliser its own condition created a second,
    # independent predicate and checked neither's relation to the other -- and the two promptly
    # disagreed on a reachable input: `workflow_dispatch` carries no ref restriction, so a dispatch
    # on an arbitrary branch made the source condition false and the finaliser condition true.
    #
    # So the finaliser may carry a condition, but only one written down here by a human, and the
    # obligation that comes with writing it down is stated at the contract field: the finaliser
    # condition MUST IMPLY the source condition. Today it is a single disjunct of it, which is
    # checkable by eye. No gate can decide implication between two expressions in a language with
    # contexts, case-insensitive functions and short-circuit -- and a substring scan for `always(`
    # is not that gate. It loses to `ALWAYS()`, to `always ()`, to the same state spelled as a
    # context (`needs.*.result != 'cancelled'`), and to every condition that names no status
    # function at all yet still widens reachability -- which is the shape that actually got through.
    #
    # An exact comparison cannot be out-enumerated, needs no parser, and inverts the burden: an
    # expression must be reviewed into the contract to run at all.
    require(final.get("if") == contract.get("finalizer_if"),
            "finalizer run condition must be exactly the reviewed one")
    require(final.get("permissions") == contract.get("finalizer_permissions"),
            "finalizer authority must be exactly the reviewed set")
    require(final.get("environment") == "package-signing", "finalizer must use the signing environment")
    require(final.get("runs-on") == "ubuntu-latest", "finalizer requires a fresh hosted runner")
    require("secrets." not in str(final.get("env", {})), "signing secrets must be step-scoped")
    # THE UNSIGNED OPT-OUT, PINNED, AND THE SAME VALUE IN BOTH WORKFLOWS.
    #
    # Shipping unsigned is a legitimate decision while no certificate exists. What it must not be is
    # an AMBIENT one: this read a repository variable with a permissive fallback, so the absence of a
    # decision resolved to consent -- while the error messages on both sides promise, verbatim, that
    # "a missing secret is NOT taken as consent to ship unsigned". The refusal they describe could
    # not be reached. The opt-out is now a committed literal, and pinning it here means weakening it
    # costs a reviewed contract change rather than a settings click nobody sees.
    #
    # Both workflows must carry the same value, because they decide two halves of one question: the
    # producer decides whether to BUILD an unsigned promotable set, the publisher whether to PUSH
    # one. release.yml asks a future reader to keep them in step "so the two never disagree" -- an
    # obligation nothing enforced until now. A disagreement is the expensive case: every release
    # built unsigned and then refused at the last gate before the push, or the reverse.
    opt_out = contract.get("unsigned_release_opt_out")
    require(final.get("env", {}).get("ALLOW_UNSIGNED_RELEASE") == opt_out,
            "unsigned-release opt-out must be the reviewed committed value")
    if release is not None:
        publishers = [job for job in jobs_of(release).values()
                      if "ALLOW_UNSIGNED_RELEASE" in (job.get("env") or {})]
        require(bool(publishers), "the release workflow must state its unsigned-release decision")
        require(all(job["env"]["ALLOW_UNSIGNED_RELEASE"] == opt_out for job in publishers),
                "producing build and release workflow must agree on the unsigned-release opt-out")
    for step in steps_of(final):
        use, run = step_uses(step), step_run(step)
        if use:
            require(bool(re.fullmatch(r"actions/(setup-dotnet|download-artifact|attest-build-provenance|attest-sbom|upload-artifact)@[a-f0-9]{40}", use)), "finalizer action must be an approved pinned tool")
        require(not any(token in use for token in ("checkout", "cache", "./")), "finalizer cannot checkout source, restore caches, or invoke local actions")
        require(not re.search(r"\bdotnet\s+(?:build|pack|restore|tool\s+restore)\b", run), "finalizer cannot execute source/build tooling")
        require(not re.search(r"\b(?:bash|pwsh|python3?)\s+[\"']?(?:\./)?official-handoff", run), "finalizer cannot execute downloaded helpers")
        require(not step.get("continue-on-error"), "finalizer checks cannot soften failure")
    downloads = any_download(final)
    require(len(downloads) == 1, "finalizer must download exactly one internal handoff")
    if len(downloads) == 1:
        settings = step_with(downloads[0])
        require(settings.get("artifact-ids") == "${{ needs.build-packages.outputs.handoff-id }}", "handoff must be selected by producer artifact ID")
        require(settings.get("digest-mismatch") == "error", "handoff digest mismatch must fail")
        require(not any(key in settings for key in ("name", "pattern", "run-id", "repository", "github-token")), "handoff cannot select another run or repository")
    names = [step.get("name") for step in steps_of(final)]
    # THE REVIEWED STEP LIST, WIRED. The contract carried this array and nothing read it: the only
    # human-legible description of the privileged job was bound to no assertion, and it had already
    # drifted out of agreement with the `ordered` subsequence below. A decorative field that reads
    # like reviewed content is worse than no field, because a reviewer reads it and believes it.
    # Checking it here is also what turns "a step was added to the privileged job" from an opaque
    # digest mismatch into a finding that names the step. `ordered` below is a different and weaker
    # property -- relative order of the steps that must not be reordered -- and both are wanted.
    require(names == contract.get("steps"), "finalizer steps must be exactly the reviewed list, in order")
    ordered = ["Verify the handoff artifact identity", "Download the verified unsigned handoff",
               "Verify unsigned handoff contents", "Decide whether this build must be signed",
               "Verify signing environment protections", "Sign the shipping packages",
               "Verify signing preserved package payloads", "Record package hashes", "Emit the build receipt",
               # Packed BEFORE provenance, or the archive is not a subject and a consumer is back to
               # trusting whichever job assembled it.
               "Pack the single attestable release archive",
               "Attest build provenance for the canonical package set", "Attest the SBOM against the packages it describes",
               "Upload the canonical package set"]
    require(all(names.count(name) == 1 for name in ordered), "finalizer must contain every unique verification/publication step")
    if all(names.count(name) == 1 for name in ordered):
        positions = [names.index(name) for name in ordered]
        require(positions == sorted(positions), "handoff, signing, payload verification and final attestation order is invalid")
    for step in steps_of(final):
        if step.get("name") in ordered:
            permitted = "steps.signing.outputs.sign == 'true'" if step.get("name") in (
                "Verify signing environment protections", "Sign the shipping packages") else None
            require(step.get("if") == permitted, "required finalization step has an unexpected skip condition")
    transfers = uploads_artifact(source, "official-build-handoff-${{ github.run_id }}-${{ github.run_attempt }}")
    require(len(transfers) == 1 and transfers[0].get("id") == "handoff", "source must upload one run/attempt-specific handoff")
    require([step for step in steps_of(source) if "upload-artifact" in step_uses(step)] == transfers, "source must not publish rival package artifacts")
    outputs = source.get("outputs", {})
    require(outputs.get("handoff-id") == "${{ steps.handoff.outputs.artifact-id }}" and
            outputs.get("handoff-digest") == "${{ steps.handoff.outputs.artifact-digest }}" and
            outputs.get("manifest-sha256") == "${{ steps.transfer.outputs.manifest-sha256 }}", "source must export immutable transfer evidence")
    return problems


# ---------------------------------------------------------------------------- fixtures

def compliant_fixtures():
    """A minimal tree that satisfies every assertion. The self-test mutates copies of this."""
    official = {
        "name": "Official Build",
        "jobs": {
            "official-build": {
                "permissions": {"id-token": "write", "attestations": "write"},
                "steps": [
                    {"name": "Pack", "run": "dotnet pack eng/ci/shards/ShippingOnly.slnf -o packages"},
                    # Before the hash, deliberately: signing rewrites the package, so a manifest
                    # taken first would describe a file that no longer exists.
                    {"name": "Sign", "run": "dotnet nuget sign packages/*.nupkg --certificate-path $CERT --overwrite"},
                    {"name": "Hash", "run": "sha256sum *.nupkg | tee SHA256SUMS.txt"},
                    {"name": "Receipt", "run": "echo '{}' > packages/build-receipt.json"},
                    {"name": "SBOM", "run": "dotnet CycloneDX ./src -o ./sbom -F Json"},
                    {"name": "Archive", "shell": "pwsh", "run": "$ErrorActionPreference = 'Stop'  # inline; this job has no checkout"},
                    {"name": "Provenance", "uses": "actions/attest-build-provenance@v4",
                     "with": {"subject-path": "packages/*.nupkg\npackages/*.zip\nsbom/bom.json"}},
                    {"name": "SBOM attestation", "uses": "actions/attest-sbom@v4",
                     "with": {"subject-path": "packages/*.nupkg", "sbom-path": "sbom/bom.json"}},
                    {"name": "Upload", "uses": "actions/upload-artifact@v7",
                     "with": {"name": "packages",
                              "path": "packages/*.nupkg\npackages/*.zip\npackages/SHA256SUMS.txt\npackages/build-receipt.json"}},
                ],
            }
        },
    }
    release = {
        "name": "Release",
        "jobs": {
            "build-packages": {
                "outputs": {"official_" + name: "${{ steps.official.outputs." + name + " }}" for name in ("run_id", "run_attempt", "source_sha")},
                "steps": [
                    {"name": "Admit", "uses": "actions/download-artifact@v8",
                     "with": {"name": "packages", "run-id": "${{ steps.official.outputs.run-id }}",
                              "github-token": "${{ github.token }}"}},
                    {"name": "Require an official build",
                     "run": "if [ -z \"$RUN_ID\" ]; then echo '::error::REFUSE: no successful official build for this commit'; exit 3; fi"},
                    {"name": "Verify hashes", "run": "sha256sum -c SHA256SUMS.txt"},
                    {"name": "Verify attestation",
                     "run": "gh attestation verify packages/*.nupkg --repo $GITHUB_REPOSITORY "
                            "--signer-workflow $GITHUB_REPOSITORY/.github/workflows/official-build.yml"},
                    {"name": "Verify version",
                     "run": "if [ \"$EMBEDDED\" != \"$VERSION\" ]; then echo 'version mismatch'; exit 1; fi"},
                    {"name": "Re-upload the admitted set", "uses": "actions/upload-artifact@v7",
                     "with": {"name": "packages",
                              "path": "packages/*.nupkg\npackages/*.zip\n"
                                      "packages/SHA256SUMS.txt\npackages/build-receipt.json"}},
                ]
            },
            "staging-validation": {
                "needs": ["build-packages"],
                "steps": [{"uses": "actions/download-artifact@v8", "with": {"name": "packages"}}],
            },
            "create-release": {
                "needs": ["staging-validation"],
                "steps": [
                    {"uses": "actions/download-artifact@v8", "with": {"name": "packages"}},
                    {"uses": "softprops/action-gh-release@v2",
                     "with": {"draft": True, "fail_on_unmatched_files": True,
                              "files": "all-packages/" + ARCHIVE_ASSET + "\nsbom/bom.json"}},
                ],
            },
            "publish-nuget": {
                "needs": ["staging-validation", "create-release"],
                "steps": [
                    {"uses": "actions/download-artifact@v8", "with": {"name": "packages"}},
                    {"name": "Re-verify provenance",
                     "run": "gh attestation verify packages/*.nupkg --repo $GITHUB_REPOSITORY "
                            "--signer-workflow $GITHUB_REPOSITORY/.github/workflows/official-build.yml"},
                    {"name": "Push", "run": "dotnet nuget push packages/*.nupkg -s https://api.nuget.org/v3/index.json"},
                ],
            },
            "finalize-release": {
                "needs": ["publish-nuget"],
                "if": "needs.publish-nuget.result == 'success'",
                "steps": [{"run": "gh release edit --draft=false"}],
            },
        },
    }
    ci = {
        "name": "CI",
        "jobs": {
            "package": {
                "steps": [
                    # Packing for validation is fine: nothing uploads it, so nothing can promote it.
                    {"name": "Package validation", "run": "dotnet pack eng/ci/shards/ShippingOnly.slnf -o ./packages"},
                ]
            }
        },
    }
    rehearsal = {
        "name": "Release Rehearsal",
        "jobs": {"release-rehearsal": {"steps": [{"run": "./eng/ci/release-rehearsal.ps1"}]}},
    }
    for job_name, name, packages, source in (
        ("build-packages", "Verify exact SBOM attestation binding", "packages", "steps.official.outputs."),
        ("create-release", "Reverify exact SBOM binding before release assets", "all-packages", "needs.build-packages.outputs.official_")):
        steps = release["jobs"][job_name]["steps"]
        binding = {"name": name, "shell": "bash", "timeout-minutes": 10,
                   "env": {variable: "${{ " + source + field + " }}" for variable, field in
                           (("EXPECTED_RUN_ID", "run_id"), ("EXPECTED_RUN_ATTEMPT", "run_attempt"), ("EXPECTED_SOURCE_SHA", "source_sha"))},
                   "run": "python3 eng/ci/verify-sbom-binding.py --packages " + packages + " --bom sbom/bom.json --repo $REPO --sha $SHA --run $RUN --attempt $ATTEMPT --evidence proof"}
        # Source fixture has no SBOM consumer; add the real re-upload boundary after its verifier.
        if job_name == "build-packages":
            steps.append(binding)
            steps.append({"uses": "actions/upload-artifact@v7", "with": {"name": "release-cyclonedx-sbom", "path": "sbom/bom.json"}})
        else:
            steps.insert(1, binding)
    # `on:` is written explicitly under the boolean key PyYAML will hand back on load, so the
    # A7 trigger arm exercises the same code path the real workflow takes.
    for wf in (rehearsal,):
        wf[True] = {
            "push": {"paths": [".github/workflows/release.yml", ".github/workflows/official-build.yml"]},
            "pull_request": {"paths": [".github/workflows/release.yml", ".github/workflows/official-build.yml"]},
        }
    return {RELEASE_WF: release, OFFICIAL_WF: official, "ci.yml": ci, REHEARSAL_WF: rehearsal}


def _admission(wfs):
    return wfs[RELEASE_WF]["jobs"]["build-packages"]


def _producer(wfs):
    return wfs[OFFICIAL_WF]["jobs"]["official-build"]


def _move_sign_after_hash(job):
    """The exact regression this assertion exists for: signing that drifted downstream of the
    measurement it invalidates."""
    steps = job["steps"]
    sign = next(s for s in steps if "dotnet nuget sign" in str(s.get("run") or ""))
    steps.remove(sign)
    at = next(i for i, s in enumerate(steps) if "sha256sum" in str(s.get("run") or ""))
    steps.insert(at + 1, sign)


def _drop_step(job, token):
    job["steps"] = [s for s in job["steps"]
                    if token not in str(s.get("run") or "") and token not in str(s.get("uses") or "")]


MUTATIONS = [
    ("A1", "release rebuilds via dotnet pack",
     lambda w: _admission(w)["steps"].append({"run": "dotnet pack eng/ci/shards/ShippingOnly.slnf"})),
    ("A1", "release rebuilds the shipping filter",
     lambda w: _admission(w)["steps"].append({"run": "dotnet build eng/ci/shards/ShippingOnly.slnf -c Release"})),
    # The rival-producer arms. A job NAME is not the property, so these move the defect to a job the
    # named checks above do not look at -- the shape that would otherwise pass while the release
    # workflow still mints its own package set.
    ("A1", "a differently-named release job mints the package set",
     lambda w: w[RELEASE_WF]["jobs"].__setitem__("repack", {
         "steps": [{"run": "dotnet pack eng/ci/shards/ShippingOnly.slnf -o packages"},
                   {"uses": "actions/upload-artifact@v7",
                    "with": {"name": "packages", "path": "packages/*.nupkg"}}]})),
    ("A2", "a second workflow also originates the package set",
     lambda w: w["ci.yml"]["jobs"].__setitem__("rival", {
         "steps": [{"run": "dotnet pack eng/ci/shards/ShippingOnly.slnf -o packages"},
                   {"uses": "actions/upload-artifact@v7",
                    "with": {"name": "packages", "path": "packages/*.nupkg"}}]})),
    ("A2", "the producing workflow is deleted",
     lambda w: w.pop(OFFICIAL_WF)),
    ("A2", "producer stops attesting the SBOM",
     lambda w: _drop_step(_producer(w), "attest-sbom")),
    ("A2", "producer stops attesting provenance",
     lambda w: _drop_step(_producer(w), "attest-build-provenance")),
    ("A2", "producer stops generating an SBOM",
     lambda w: _drop_step(_producer(w), "CycloneDX")),
    ("A2", "producer stops hashing",
     lambda w: _drop_step(_producer(w), "sha256sum")),
    ("A2", "the hash manifest is left off the artifact",
     lambda w: _producer(w)["steps"][-1]["with"].__setitem__("path", "packages/*.nupkg\npackages/build-receipt.json")),
    ("A2", "the build receipt is left off the artifact",
     lambda w: _producer(w)["steps"][-1]["with"].__setitem__("path", "packages/*.nupkg\npackages/SHA256SUMS.txt")),
    ("A3", "the release workflow attests a downloaded copy",
     lambda w: _admission(w)["steps"].append(
         {"uses": "actions/attest-build-provenance@v4", "with": {"subject-path": "packages/*.nupkg"}})),
    ("A4", "admission stops verifying hashes",
     lambda w: _drop_step(_admission(w), "sha256sum -c")),
    ("A4", "admission stops verifying attestation",
     lambda w: _drop_step(_admission(w), "gh attestation verify")),
    ("A4", "admission stops checking the version",
     lambda w: _drop_step(_admission(w), "$EMBEDDED")),
    ("A4", "admission loses its REFUSE path",
     lambda w: _drop_step(_admission(w), "REFUSE")),
    ("A4", "admission downloads from its own run instead of the official build",
     lambda w: _admission(w)["steps"][0].__setitem__("with", {"name": "packages"})),
    ("A4", "a consumer is no longer gated behind admission",
     lambda w: w[RELEASE_WF]["jobs"]["staging-validation"].__setitem__("needs", [])),
    ("A5", "the release is created already published",
     lambda w: next(step for step in w[RELEASE_WF]["jobs"]["create-release"]["steps"] if "action-gh-release" in step_uses(step))["with"].__setitem__("draft", False)),
    ("A5", "finalize runs with always()",
     lambda w: w[RELEASE_WF]["jobs"]["finalize-release"].__setitem__(
         "if", "always() && needs.publish-nuget.result == 'success'")),
    ("A5", "finalize no longer requires publish to have succeeded",
     lambda w: w[RELEASE_WF]["jobs"]["finalize-release"].__setitem__("if", "")),
    ("A6", "a rival suffixed package artifact appears",
     lambda w: _producer(w)["steps"].append(
         {"uses": "actions/upload-artifact@v7", "with": {"name": "packages-ubuntu", "path": "packages/*.nupkg"}})),
    ("A6", "the orphaned build artifact uploads packages under a second name",
     lambda w: w["ci.yml"]["jobs"]["package"]["steps"].append(
         {"uses": "actions/upload-artifact@v7", "with": {"name": "build-artifacts", "path": "./packages/*.nupkg"}})),
    ("A7", "the rehearsal stops firing on producer edits",
     lambda w: w[REHEARSAL_WF][True]["push"].__setitem__("paths", [".github/workflows/release.yml"])),
    # The four shapes of "the bytes changed after they were measured". The first is the defect as
    # it was actually found; the second is the same defect one job upstream.
    ("A8", "the release workflow signs the packages it publishes",
     lambda w: w[RELEASE_WF]["jobs"][PUBLISH_JOB]["steps"].append(
         {"name": "Sign", "run": "dotnet nuget sign packages/*.nupkg --overwrite"})),
    ("A8", "the producer signs AFTER hashing",
     lambda w: _move_sign_after_hash(_producer(w))),
    ("A8", "the producer stops signing altogether",
     lambda w: _drop_step(_producer(w), "dotnet nuget sign")),
    ("A8", "the push is no longer preceded by a provenance re-check",
     lambda w: _drop_step(w[RELEASE_WF]["jobs"][PUBLISH_JOB], "gh attestation verify")),
    ("A4", "admission verifies the attestation without pinning the signer",
     lambda w: _unpin_signer(_admission(w))),
    ("A8", "the pre-push re-verification stops pinning the signer",
     lambda w: _unpin_signer(w[RELEASE_WF]["jobs"][PUBLISH_JOB])),
]



def _unpin_signer(job):
    """Strip --signer-workflow from a job's attestation verification, leaving --repo in place.

    This is the mutation that matters: dropping the whole step is already covered, and a gate that
    only detects the step's absence passes a verification that runs and binds the wrong identity.
    """
    for step in job.get("steps", []):
        run = step.get("run", "")
        if "gh attestation verify" in run and "--signer-workflow" in run:
            head, _, _ = run.partition("--signer-workflow")
            step["run"] = head.rstrip()
    return job

# Additional assertion population: existing A1-A9 labels and effects remain.
MUTATIONS.extend([
    ("A10", "raw BOM is removed from origin provenance", lambda w: next(step for step in steps_of(_producer(w)) if "attest-build-provenance" in step_uses(step))["with"].__setitem__("subject-path", "packages/*.nupkg")),
    ("A10", "first SBOM admission is removed", lambda w: _admission(w).__setitem__("steps", [step for step in steps_of(_admission(w)) if step.get("name") != "Verify exact SBOM attestation binding"])),
    ("A10", "release asset SBOM recheck is removed", lambda w: w[RELEASE_WF]["jobs"]["create-release"].__setitem__("steps", [step for step in steps_of(w[RELEASE_WF]["jobs"]["create-release"]) if step.get("name") != "Reverify exact SBOM binding before release assets"])),
    ("A10", "trusted attempt identity is dropped", lambda w: _admission(w)["outputs"].pop("official_run_attempt")),
    ("A10", "unsigned SBOM reupload glob is restored", lambda w: next(step for step in steps_of(_admission(w)) if step_with(step).get('name') == 'release-cyclonedx-sbom')['with'].__setitem__('path', 'sbom/**')),
    ("A10", "unsigned SBOM release attachment glob is restored", lambda w: next(step for step in steps_of(w[RELEASE_WF]['jobs']['create-release']) if 'action-gh-release' in step_uses(step))['with'].__setitem__('files', 'packages/*.nupkg\nsbom/**/*.json\nsbom/**/*.xml')),
    # The single release asset stops being an attestation subject: still attached, still the only
    # thing a consumer downloads, and now unsigned. The failure is silent to every other arm.
    ("A10", "the release archive is dropped from origin provenance",
     lambda w: next(step for step in steps_of(_producer(w)) if "attest-build-provenance" in step_uses(step))
     ["with"].__setitem__("subject-path", "packages/*.nupkg\nsbom/bom.json")),
    # NO ARM HERE FOR THE A9 REPOSITORY-PATH ASSERTION, DELIBERATELY, AND THE REASON IS WORTH
    # STATING: this mutation list is applied to the SYNTHETIC fixture below, whose official
    # workflow has no `packages` job -- so a mutation aimed at the privileged finalizer edits a job
    # the A9 family never inspects and is reported as vacuous when the assertion is in fact live.
    # The A9 family has never had a fixture-backed arm for that reason. The assertion was instead
    # RED-proven against a mutated COPY of the real workflow tree, via --workflows: the pack step's
    # body was changed back to invoking a repository script and the gate refused, naming the step.
    # Reproduce it that way; do not add it here expecting it to work.
    #
    # The quietest failure available: a release created, announced and finalized with no packages
    # attached, and every step green.
    ("A10", "an unmatched release asset name is allowed to warn instead of fail",
     lambda w: next(step for step in steps_of(w[RELEASE_WF]['jobs']['create-release'])
                    if 'action-gh-release' in step_uses(step))['with'].__setitem__('fail_on_unmatched_files', False)),
    # Packed but never carried: the release then attaches a name that matches no file, which fails
    # late and blames the attachment rather than the artifact.
    ("A2", "the archive is left out of the canonical artifact",
     lambda w: next(step for step in steps_of(_producer(w)) if "upload-artifact" in step_uses(step))
     ["with"].__setitem__("path", "packages/*.nupkg\npackages/SHA256SUMS.txt\npackages/build-receipt.json")),
    # Carried by the producer and dropped by the re-upload every later job actually reads. This is
    # the live defect that failed a release: the producing build's artifact held the archive, the
    # release's own copy of it did not, and the attachment step was the first thing to notice.
    ("A2", "the release re-uploads the package set without the archive",
     lambda w: next(step for step in steps_of(w[RELEASE_WF]['jobs'][ADMISSION_JOB])
                    if "upload-artifact" in step_uses(step))
     ["with"].__setitem__("path", "packages/*.nupkg\npackages/SHA256SUMS.txt\npackages/build-receipt.json")),
])


def write_fixtures(directory, workflows):
    for name, doc in workflows.items():
        with open(os.path.join(directory, name), "w", encoding="utf-8") as handle:
            yaml.safe_dump(doc, handle, sort_keys=False)


def self_test():
    """Prove every assertion can FAIL, and that a compliant tree PASSES.

    Both arms are required. A gate proven only to fail is satisfied by one that rejects
    everything, and a gate proven only to pass is satisfied by one that asserts nothing."""
    failures = []
    tmp = tempfile.mkdtemp(prefix="promotion-contract-selftest-")

    # LIVENESS: a compliant tree must come back clean. Without this arm, every mutation
    # below would still go red under a gate that simply always fails.
    base = os.path.join(tmp, "compliant")
    os.makedirs(base)
    write_fixtures(base, compliant_fixtures())
    parsed, refusal = load_workflows(base)
    if refusal:
        failures.append(f"compliant fixture REFUSED to load: {refusal}")
    else:
        problems = check(parsed)
        if problems:
            failures.append("compliant fixture reported " + str(len(problems)) +
                            " problem(s): " + "; ".join(str(p) for p in problems))
        else:
            print("SELF-TEST: PASS -- a compliant workflow tree is accepted (liveness)")

    # SAFETY: each mutation must be caught, and caught BY THE ASSERTION IT VIOLATES. A gate
    # that goes red for the wrong reason is not binding the property it advertises.
    for index, (assertion, label, mutate) in enumerate(MUTATIONS):
        case_dir = os.path.join(tmp, f"case{index:02d}")
        os.makedirs(case_dir)
        mutated = copy.deepcopy(compliant_fixtures())
        mutate(mutated)
        write_fixtures(case_dir, mutated)
        parsed, refusal = load_workflows(case_dir)
        if refusal:
            failures.append(f"[{assertion}] {label}: fixture REFUSED to load: {refusal}")
            continue
        problems = check(parsed)
        hit = [p for p in problems if p.assertion == assertion]
        if not problems:
            failures.append(f"[{assertion}] {label}: mutation went UNDETECTED -- the gate is vacuous here")
        elif not hit:
            failures.append(f"[{assertion}] {label}: caught, but by "
                            f"{sorted({p.assertion for p in problems})} rather than {assertion}")
        else:
            print(f"SELF-TEST: PASS -- {assertion} goes RED when {label} (safety)")

    # SAFETY: an unreadable subject must REFUSE, never report a clean contract.
    parsed, refusal = load_workflows(os.path.join(tmp, "does-not-exist"))
    if parsed is not None or not refusal:
        failures.append("a missing workflow directory did not REFUSE")
    else:
        print("SELF-TEST: PASS -- an unreadable workflow tree REFUSES rather than passing (safety)")

    empty = os.path.join(tmp, "empty")
    os.makedirs(empty)
    parsed, refusal = load_workflows(empty)
    if parsed is not None or not refusal:
        failures.append("an empty workflow directory did not REFUSE")
    else:
        print("SELF-TEST: PASS -- an empty workflow tree REFUSES rather than passing vacuously (safety)")

    if failures:
        for item in failures:
            print(f"SELF-TEST: FAIL -- {item}")
        return EXIT_FAIL
    print(f"SELF-TEST: the promotion-contract gate is non-vacuous "
          f"({len(MUTATIONS)} mutations, each caught by its own assertion).")
    return EXIT_PASS


# --------------------------------------------------------------------------------- main

def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--workflows", default=".github/workflows",
                        help="directory holding the workflow files to assert over")
    parser.add_argument("--self-test", action="store_true",
                        help="prove every assertion can fail, then exit")
    args = parser.parse_args(argv)

    if args.self_test:
        return self_test()

    workflows, refusal = load_workflows(args.workflows)
    if refusal:
        print(f"::error::REFUSE: {refusal}. Nothing was measured -- this is not a pass.")
        return EXIT_REFUSE

    problems = check(workflows)
    if problems:
        for problem in problems:
            print(f"::error::{problem}")
        by_assertion = sorted({p.assertion for p in problems})
        print(f"\nPROMOTION CONTRACT: FAILED -- {len(problems)} violation(s) "
              f"across {', '.join(by_assertion)}")
        return EXIT_FAIL

    # Enumerate what was actually checked. A success message that under-reports its own
    # coverage cannot tell a reader whether a newly-added arm ran at all.
    print("PROMOTION CONTRACT: PASSED -- checked that the release workflow neither packs nor "
          "builds the shipping set (A1); that the producing workflow packs, hashes, generates an "
          "SBOM and attests both provenance and SBOM over the artifact it uploads, carrying the "
          "hash manifest and build receipt with it (A2); that only the isolated official finalizer "
          "may attest its verified internal handoff, and release never re-attests (A3); that admission "
          "pulls the set cross-run and verifies hashes, attestation and version, refuses without "
          "an official build, and gates every consumer behind itself (A4); that the release is "
          "created as a draft and finalized only on a successful publish, without always() (A5); "
          "that exactly one package artifact name exists and no rival is uploaded or downloaded "
          "(A6); that the rehearsal fires on edits to both workflows it asserts about (A7); and "
          "that nothing rewrites the promoted bytes after they are measured -- the producer signs "
          "before it hashes, the release workflow signs nowhere, and the push is preceded by a "
          "provenance re-check (A8). Split finalizers additionally enforce the reviewed executable "
          "and authority contract; rehearsal cannot reference signing credentials (A9).")
    return EXIT_PASS


if __name__ == "__main__":
    sys.exit(main())
