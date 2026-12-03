import type { ReactNode } from 'react';
import clsx from 'clsx';
import Link from '@docusaurus/Link';
import useDocusaurusContext from '@docusaurus/useDocusaurusContext';
import Layout from '@theme/Layout';
import Heading from '@theme/Heading';
import CodeBlock from '@theme/CodeBlock';

import styles from './index.module.css';

/**
 * Base path for links into the docs from this standalone page.
 *
 * Docs-internal links are relative and therefore version-aware for free. This page is
 * outside the docs plugin, so a hardcoded `/docs/...` would keep resolving to the default
 * version — which becomes the STALE stable release the moment one ships. Reading the path
 * the config computed keeps these links pointing at the same docs the sidebar shows.
 */
function useDocsBase(): string {
  const { siteConfig } = useDocusaurusContext();
  const versionPath = (siteConfig.customFields?.currentDocsPath as string | undefined) ?? '';
  return versionPath ? `/docs/${versionPath}` : '/docs';
}

// --- SVG Icon Components (brand cyan #00d4ff) ---

function IconGitHub() {
  return (
    <svg width="20" height="20" viewBox="0 0 16 16" fill="currentColor" xmlns="http://www.w3.org/2000/svg" aria-hidden="true" style={{ marginRight: '0.5rem', verticalAlign: 'text-bottom' }}>
      <path d="M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82.72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27s1.36.09 2 .27c1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95.29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38A8.01 8.01 0 0016 8c0-4.42-3.58-8-8-8z" />
    </svg>
  );
}

function IconLightning() {
  return (
    <svg width="40" height="40" viewBox="0 0 40 40" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
      <path d="M22 4L8 24h10l-2 12 14-20H20l2-12z" fill="var(--dispatch-primary)" />
    </svg>
  );
}

function IconTimeline() {
  return (
    <svg width="40" height="40" viewBox="0 0 40 40" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
      <path d="M8 8v24h24" stroke="var(--dispatch-primary)" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round" />
      <circle cx="14" cy="26" r="3" fill="var(--dispatch-primary)" />
      <circle cx="22" cy="18" r="3" fill="var(--dispatch-primary)" />
      <circle cx="30" cy="12" r="3" fill="var(--dispatch-primary)" />
      <path d="M14 26l8-8 8-6" stroke="var(--dispatch-primary)" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round" opacity="0.5" />
    </svg>
  );
}

function IconShield() {
  return (
    <svg width="40" height="40" viewBox="0 0 40 40" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
      <path d="M20 4L6 10v10c0 8.4 5.6 16.2 14 18 8.4-1.8 14-9.6 14-18V10L20 4z" fill="var(--dispatch-primary)" opacity="0.15" />
      <path d="M20 4L6 10v10c0 8.4 5.6 16.2 14 18 8.4-1.8 14-9.6 14-18V10L20 4z" stroke="var(--dispatch-primary)" strokeWidth="2" strokeLinejoin="round" />
      <path d="M15 20l4 4 6-8" stroke="var(--dispatch-primary)" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

function IconPipeline() {
  return (
    <svg width="40" height="40" viewBox="0 0 40 40" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
      <rect x="4" y="16" width="8" height="8" rx="2" fill="var(--dispatch-primary)" />
      <rect x="16" y="16" width="8" height="8" rx="2" fill="var(--dispatch-primary)" opacity="0.7" />
      <rect x="28" y="16" width="8" height="8" rx="2" fill="var(--dispatch-primary)" opacity="0.4" />
      <path d="M12 20h4M24 20h4" stroke="var(--dispatch-primary)" strokeWidth="2" strokeLinecap="round" />
    </svg>
  );
}

function IconServer() {
  return (
    <svg width="40" height="40" viewBox="0 0 40 40" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
      <rect x="6" y="6" width="28" height="10" rx="3" stroke="var(--dispatch-primary)" strokeWidth="2" />
      <circle cx="12" cy="11" r="2" fill="var(--dispatch-primary)" />
      <rect x="6" y="24" width="28" height="10" rx="3" stroke="var(--dispatch-primary)" strokeWidth="2" />
      <circle cx="12" cy="29" r="2" fill="var(--dispatch-primary)" />
      <path d="M20 16v8" stroke="var(--dispatch-primary)" strokeWidth="2" strokeLinecap="round" strokeDasharray="2 2" />
    </svg>
  );
}

function IconSwap() {
  return (
    <svg width="40" height="40" viewBox="0 0 40 40" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">
      <path d="M10 14h20l-6-6" stroke="var(--dispatch-primary)" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round" />
      <path d="M30 26H10l6 6" stroke="var(--dispatch-primary)" strokeWidth="2.5" strokeLinecap="round" strokeLinejoin="round" opacity="0.6" />
    </svg>
  );
}

// Hero paper airplane illustration (decorative, matches brand logo geometry)
function HeroAirplanes() {
  return (
    <div className={styles.heroIllustrationRight} aria-hidden="true">
      <svg width="500" height="300" viewBox="0 0 500 300" fill="none" xmlns="http://www.w3.org/2000/svg">
        {/* Horizontal trail lines from each airplane tail to left edge */}
        <line x1="0" y1="170" x2="130" y2="170" stroke="var(--dispatch-primary)" strokeWidth="1" opacity="0.15" />
        <line x1="0" y1="140" x2="215" y2="140" stroke="var(--dispatch-primary)" strokeWidth="1.2" opacity="0.2" />
        <line x1="0" y1="100" x2="310" y2="100" stroke="var(--dispatch-primary)" strokeWidth="1.5" opacity="0.3" />
        {/* Airplane 1 (smallest, farthest) — logo shape: nose right, fold left */}
        <g transform="translate(170,170) scale(0.4)" opacity="0.3">
          <path d="M0 0L-100-38L-50 0Z" fill="var(--dispatch-primary)" />
          <path d="M0 0L-100 38L-50 0Z" fill="var(--dispatch-primary)" />
          <line x1="0" y1="0" x2="-100" y2="0" stroke="var(--brand-bg-dark)" strokeWidth="5" />
        </g>
        {/* Airplane 2 (medium) */}
        <g transform="translate(270,140) scale(0.55)" opacity="0.55">
          <path d="M0 0L-100-38L-50 0Z" fill="var(--dispatch-primary)" />
          <path d="M0 0L-100 38L-50 0Z" fill="var(--dispatch-primary)" />
          <line x1="0" y1="0" x2="-100" y2="0" stroke="var(--brand-bg-dark)" strokeWidth="5" />
        </g>
        {/* Airplane 3 (largest, closest) */}
        <g transform="translate(390,100) scale(0.8)" opacity="0.85">
          <path d="M0 0L-100-38L-50 0Z" fill="var(--dispatch-primary)" />
          <path d="M0 0L-100 38L-50 0Z" fill="var(--dispatch-primary)" />
          <line x1="0" y1="0" x2="-100" y2="0" stroke="var(--brand-bg-dark)" strokeWidth="5" />
        </g>
      </svg>
    </div>
  );
}

// Excalibur sword illustration (decorative, matches brand crystalline blade)
function HeroSword() {
  return (
    <div className={styles.heroIllustrationLeft} aria-hidden="true">
      <svg width="200" height="360" viewBox="-80 -180 160 420" fill="none" xmlns="http://www.w3.org/2000/svg">
        {/* Outer blade facets */}
        <path d="M0-160L-25-85L-17.5 150L0 180" fill="var(--excalibur-primary)" opacity="0.7" />
        <path d="M0-160L25-85L17.5 150L0 180" fill="var(--excalibur-primary)" opacity="0.7" />
        {/* Inner blade facets */}
        <path d="M0-160L-12.5-85L-8.8 150L0 180" fill="var(--excalibur-light)" opacity="0.9" />
        <path d="M0-160L12.5-85L8.8 150L0 180" fill="var(--excalibur-light)" opacity="0.9" />
        {/* Center highlight */}
        <path d="M0-160L-5-85L-3.8 150L0 180" fill="var(--excalibur-lighter)" />
        <path d="M0-160L5-85L3.8 150L0 180" fill="var(--excalibur-lighter)" />
        {/* Core light */}
        <line x1="0" y1="-160" x2="0" y2="180" stroke="#e0f2fe" strokeWidth="2.5" opacity="0.6" />
        {/* Guard */}
        <polygon points="-62,150 -31,155 31,155 62,150 60,170 -60,170" fill="#0ea5e9" />
        <polygon points="-60,170 -30,174 30,174 60,170" fill="#06b6d4" opacity="0.8" />
        <rect x="-56" y="153" width="112" height="4" fill="#67e8f9" opacity="0.5" />
        {/* Grip */}
        <rect x="-12" y="174" width="24" height="35" fill="var(--brand-bg-darker)" rx="1" />
        <rect x="-10" y="176" width="20" height="30" fill="var(--brand-bg-dark)" rx="1" />
        {/* Pommel */}
        <polygon points="-22,209 0,220 22,209 19,230 -19,230" fill="#0ea5e9" />
        <circle cx="0" cy="219" r="7.5" fill="#67e8f9" />
        <circle cx="0" cy="219" r="4" fill="#e0f2fe" opacity="0.8" />
      </svg>
    </div>
  );
}

// Feature data for the landing page
const features: { title: string; icon: ReactNode; description: string }[] = [
  {
    title: 'First-Class HTTP Result Contracts',
    icon: <IconServer />,
    description:
      'Map an action straight to an endpoint with app.DispatchPostAction<TRequest, TAction, TResponse>(route). The framework turns the result into the correct HTTP status — 200 on success, 400/403/500 on failure — so there is no manual result-unwrapping. The differentiator over a hand-rolled MapPost + dispatch + branch.',
  },
  {
    title: 'Secure by Default',
    icon: <IconShield />,
    description:
      'Authorize with native ASP.NET Core [Authorize] via a standard AuthorizationHandler<GrantsAuthorizationRequirement>. Grants flow to a pluggable policy engine (Cedar or OPA) and fail closed — any evaluation fault denies the request.',
  },
  {
    title: 'Configurable Messaging',
    icon: <IconLightning />,
    description:
      'Message dispatching with configurable middleware. Allocation and latency depend on the handler, pipeline, ambient context and runtime; dated measurements and their conditions are published in the performance docs.',
  },
  {
    title: 'Event Sourcing Built-in',
    icon: <IconTimeline />,
    description:
      'First-class support for event sourcing patterns. Store events, rebuild state, and maintain a complete audit trail of your domain.',
  },
  {
    title: 'Type-Safe by Design',
    icon: <IconShield />,
    description:
      'Leverage C# generics and pattern matching for compile-time safety. No magic strings, no runtime surprises.',
  },
  {
    title: 'Middleware Pipeline',
    icon: <IconPipeline />,
    description:
      'Composable middleware for cross-cutting concerns: validation, logging, retry policies, circuit breakers, and more.',
  },
  {
    title: 'Production Ready',
    icon: <IconServer />,
    description:
      'Outbox pattern, leader election, OpenTelemetry integration, and health checks. Deploy with confidence.',
  },
  {
    title: 'Drop-in MediatR Replacement',
    icon: <IconSwap />,
    description:
      'Familiar patterns with enhanced capabilities. Migrate gradually with our compatibility layer.',
  },
];

// Quick start code example
const quickStartCode = `// 1. Define an action and its handler
public record GreetAction(string Name) : IDispatchAction<string>;

public class GreetHandler : IActionHandler<GreetAction, string>
{
    public ValueTask<string> HandleAsync(
        GreetAction action, IMessageContext context, CancellationToken ct)
        => ValueTask.FromResult($"Hello, {action.Name}!");
}

// 2. Register Dispatch — handlers are auto-discovered
builder.Services.AddDispatch();
var app = builder.Build();

// 3. Inject IDispatcher anywhere — a controller, a worker, another service.
//    This is the everyday path, and the one to reach for first.
public class Greeter(IDispatcher dispatcher)
{
    public async Task<string?> GreetAsync(string name, CancellationToken ct)
    {
        var result = await dispatcher.DispatchAsync(new GreetAction(name), ct);
        return result.Succeeded ? result.ReturnValue : null;
    }
}

// 4. Or skip the plumbing and map the action straight to an endpoint. The
//    result becomes the correct HTTP status — 200 on success, 400/403/500 on
//    failure — with no result-unwrapping of your own.
app.DispatchPostAction<GreetRequest, GreetAction, string>(
    "/greet",
    (request, _) => new GreetAction(request.Name));

public record GreetRequest(string Name);`;

function FeatureCard({ title, icon, description }: { title: string; icon: ReactNode; description: string }) {
  return (
    <div className={clsx('col col--4', styles.featureCol)}>
      <div className="feature-card">
        <div className="feature-card__icon">{icon}</div>
        <div className="feature-card__title">{title}</div>
        <p className="feature-card__description">{description}</p>
      </div>
    </div>
  );
}

function HomepageHeader() {
  const { siteConfig } = useDocusaurusContext();
  const docs = useDocsBase();
  return (
    <header className={clsx('hero', styles.heroBanner)}>
      <HeroSword />
      <HeroAirplanes />
      <div className="container">
        <div className={styles.heroContent}>
          <span className={styles.heroBadge}>Open Source .NET Framework</span>
          <Heading as="h1" className="hero__title">
            {siteConfig.title}
          </Heading>
          <p className="hero__subtitle">
            High-performance .NET messaging with first-class HTTP result contracts and secure-by-default authorization — one framework, pick your packages
          </p>
          <p className={styles.heroPrerelease}>
            <strong>10.0.0 pre-release.</strong> The API is not frozen until RC. Read the{' '}
            <Link to={`${docs}/known-issues`}>known issues</Link> before you adopt it.
          </p>
          <div className={styles.heroButtons}>
            <Link className="cta-button cta-button--primary" to={`${docs}/intro`}>
              Get Started
            </Link>
            <Link
              className="cta-button cta-button--github"
              href="https://github.com/TrigintaFaces/Excalibur"
            >
              <IconGitHub />
              View on GitHub
            </Link>
          </div>
        </div>
      </div>
    </header>
  );
}

function FeaturesSection() {
  return (
    <section className={styles.featuresSection}>
      <div className="container">
        <div className={styles.sectionHeader}>
          <Heading as="h2">Why Excalibur?</Heading>
          <p>Start with Excalibur.Dispatch for messaging. Add domain modeling, event sourcing, and sagas as you grow.</p>
        </div>
        <div className="row">
          {features.map((props, idx) => (
            <FeatureCard key={idx} {...props} />
          ))}
        </div>
      </div>
    </section>
  );
}

function DecisionMatrixSection() {
  const docs = useDocsBase();
  return (
    <section className={styles.decisionSection}>
      <div className="container">
        <div className={styles.sectionHeader}>
          <Heading as="h2">Which Packages Do You Need?</Heading>
          <p>
            194 packages across 46 families — install only what your application requires. Every
            package beyond <code>Excalibur.Dispatch</code> is optional. The{' '}
            <Link to={`${docs}/reference/package-matrix`}>Package Matrix</Link> lists all of them by
            category.
          </p>
        </div>
        <div className={styles.decisionMatrix}>
          <table>
            <thead>
              <tr>
                <th>Scenario</th>
                <th>Packages</th>
              </tr>
            </thead>
            <tbody>
              <tr>
                <td><strong>Simple messaging (MediatR replacement)</strong></td>
                <td><code>Excalibur.Dispatch</code> + <code>Excalibur.Dispatch.Abstractions</code></td>
              </tr>
              <tr>
                <td><strong>Add transport (Kafka, RabbitMQ, etc.)</strong></td>
                <td>+ <code>Excalibur.Dispatch.Transport.*</code></td>
              </tr>
              <tr>
                <td><strong>Domain modeling (aggregates, entities)</strong></td>
                <td>+ <code>Excalibur.Domain</code></td>
              </tr>
              <tr>
                <td><strong>Event sourcing with persistence</strong></td>
                <td>+ <code>Excalibur.EventSourcing</code> + <code>Excalibur.EventSourcing.SqlServer</code></td>
              </tr>
              <tr>
                <td><strong>Full CQRS/hosting with compliance</strong></td>
                <td>+ <code>Excalibur.Hosting.Web</code></td>
              </tr>
            </tbody>
          </table>
        </div>
      </div>
    </section>
  );
}

function QuickStartSection() {
  return (
    <section className="quick-start-section">
      <div className="container">
        <div className={styles.sectionHeader}>
          <Heading as="h2">Quick Start</Heading>
          <p>Get up and running in minutes</p>
        </div>
        <div className={styles.quickStartGrid}>
          <div className={styles.quickStartInstall}>
            <h3>Install the messaging core</h3>
            <CodeBlock language="bash">
{`dotnet add package Excalibur.Dispatch
# For the app.DispatchPostAction HTTP-endpoint helper:
dotnet add package Excalibur.Dispatch.Hosting.AspNetCore`}
            </CodeBlock>
            <h4 style={{ marginTop: '1rem' }}>Add packages as your architecture grows</h4>
            <CodeBlock language="bash">
{`dotnet add package Excalibur.Domain
dotnet add package Excalibur.EventSourcing
dotnet add package Excalibur.Hosting.Web`}
            </CodeBlock>
          </div>
          <div className={styles.quickStartCode}>
            <h3>Write your first handler</h3>
            <CodeBlock language="csharp" title="Program.cs">
              {quickStartCode}
            </CodeBlock>
          </div>
        </div>
      </div>
    </section>
  );
}

function PerformanceShowcaseSection() {
  const docs = useDocsBase();
  const metrics: { value: string; label: string; detail: string }[] = [
    { value: '48 B', label: 'Allocated per command', detail: 'Managed fixture, 2 December 2026; default registration with a transient handler, byte-identical in each of three processes. 24 B with singleton promotion configured.' },
    { value: '~76 ns', label: 'Command dispatch overhead', detail: 'Managed fixture, 2 December 2026; median of three processes, no-op handler, default registration. One machine, not a guarantee.' },
  ];

  return (
    <section className={styles.performanceSection}>
      <div className="container">
        <div className={styles.sectionHeader}>
          <Heading as="h2">Dated Performance Observations</Heading>
          <p>These October 17, 2026 observations describe the recorded managed benchmark fixture, not the current release or NativeAOT execution. Follow the link for its environment, raw evidence and reproduction commands.</p>
        </div>
        <div className={styles.metricsGrid}>
          {metrics.map((m, idx) => (
            <div key={idx} className={styles.metricCard}>
              <div className={styles.metricValue}>{m.value}</div>
              <div className={styles.metricLabel}>{m.label}</div>
              <div className={styles.metricDetail}>{m.detail}</div>
            </div>
          ))}
        </div>
        <div className={styles.benchmarkLink}>
          <Link to={`${docs}/performance/competitor-comparison`}>
            View the measurements and how to reproduce them
          </Link>
        </div>
      </div>
    </section>
  );
}

function CTASection() {
  const docs = useDocsBase();
  return (
    <section className={styles.ctaSection}>
      <div className="container">
        <div className={styles.ctaContent}>
          <Heading as="h2">Ready to Get Started?</Heading>
          <p>
            Build your first handler in under five minutes — one package, no database and no message
            broker required.
          </p>
          <p className={styles.ctaMigrate}>
            Coming from something else? <Link to={`${docs}/migration/from-mediatr`}>MediatR</Link>
            {' · '}
            <Link to={`${docs}/migration/from-masstransit`}>MassTransit</Link>
            {' · '}
            <Link to={`${docs}/migration/from-nservicebus`}>NServiceBus</Link>
          </p>
          <div className={styles.ctaButtons}>
            <Link className="cta-button cta-button--primary" to={`${docs}/intro`}>
              Read the Docs
            </Link>
            <Link
              className="cta-button cta-button--github"
              href="https://github.com/TrigintaFaces/Excalibur"
            >
              <IconGitHub />
              Star on GitHub
            </Link>
          </div>
        </div>
      </div>
    </section>
  );
}

export default function Home(): ReactNode {
  const { siteConfig } = useDocusaurusContext();
  return (
    <Layout
      title="Modular .NET Messaging Framework"
      description="Excalibur is a modular .NET framework for messaging, event sourcing, CQRS, and compliance. MediatR-compatible dispatch — install only the packages you need."
    >
      <HomepageHeader />
      <main>
        <FeaturesSection />
        <DecisionMatrixSection />
        <QuickStartSection />
        <PerformanceShowcaseSection />
        <CTASection />
      </main>
    </Layout>
  );
}
