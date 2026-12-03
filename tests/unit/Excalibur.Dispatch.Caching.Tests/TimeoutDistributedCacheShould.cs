// SPDX-FileCopyrightText: Copyright (c) 2026 The Excalibur Project
// SPDX-License-Identifier: LicenseRef-Excalibur-1.1 OR AGPL-3.0-or-later OR SSPL-1.0

using Excalibur.Dispatch;
using Excalibur.Dispatch.Resilience;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;

using Excalibur.Dispatch.Caching;

using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Tests.Shared.Infrastructure;

using MsOptions = Microsoft.Extensions.Options.Options;

namespace Excalibur.Dispatch.Caching.Tests;

/// <summary>
/// Verifies that the distributed cache backend is bounded by <see cref="CacheBehaviorOptions.CacheTimeout"/>
/// and that the bound degrades to a miss rather than to a failure.
/// </summary>
/// <remarks>
/// Every arm is paired. A decorator that abandoned every call would satisfy the safety assertions alone
/// while being completely useless, so each "slow call is abandoned" arm has a "healthy call still returns
/// its value" partner.
/// </remarks>
[Trait("Category", "Unit")]
[Trait("Component", "Caching")]
[Trait("Feature", "Resilience")]
public sealed class TimeoutDistributedCacheShould : UnitTestBase
{
	private static readonly TimeSpan Deadline = TestTimeouts.Scale(TimeSpan.FromMilliseconds(200));

	private readonly TestMeterFactory _meterFactory = new();

	/// <inheritdoc />
	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			_meterFactory.Dispose();
		}

		base.Dispose(disposing);
	}

	[Fact]
	public async Task ReturnTheStoredValue_WhenTheBackendReadIsFastEnough()
	{
		// LIVENESS. A decorator that always reported a miss would pass every safety arm below.
		var backend = new ControllableCache();
		backend.Store("k", [1, 2, 3]);
		var cache = Create(backend);

		var value = await cache.GetAsync("k", CancellationToken.None);

		value.ShouldBe([1, 2, 3]);
	}

	[Fact]
	public async Task ReportAMiss_WhenTheBackendReadOutlastsTheDeadline()
	{
		// SAFETY. A stalled backend must cost the deadline, not the length of the stall.
		//
		// The deadline is spent on an INJECTED clock. This arm used to let the backend stall for real and
		// assert the call returned inside Deadline * 10, which measures the host as much as the decorator:
		// under a full-shard run it failed at 2.51s against a 2s bound while the decorator was behaving
		// correctly -- the timeout fired on time and the thread pool simply did not reach the continuation.
		// A timing bound a busy CI host can cross is a red build with no defect behind it, and this shard is
		// release-blocking. The property asserted is unchanged; the two arms below already prove it this way.
		var backend = new ControllableCache { GetDelay = Deadline * 20 };
		backend.Store("k", [1, 2, 3]);
		var timeProvider = new FakeTimeProvider();
		var cache = new TimeoutDistributedCache(
			backend,
			MsOptions.Create(OptionsWith(Deadline)),
			_meterFactory,
			NullLogger<TimeoutDistributedCache>.Instance,
			circuitBreaker: null,
			timeProvider);

		var elapsed = Stopwatch.StartNew();
		var pending = cache.GetAsync("k", CancellationToken.None);

		// Wait for the backend to be ENTERED before advancing: the deadline source is created before the
		// operation is invoked, so entry proves the timer exists and the advance cannot be lost.
		await backend.Entered.Task;
		timeProvider.Advance(Deadline + TimeSpan.FromTicks(1));

		var value = await pending;
		elapsed.Stop();

		value.ShouldBeNull("a backend that outlasts the deadline is reported as a miss, so the handler runs");
		elapsed.Elapsed.ShouldBeLessThan(
			backend.GetDelay,
			"the caller must be released when the DEADLINE elapses, not when the backend finally returns");
	}

	[Fact]
	public async Task CompleteTheWrite_WhenTheBackendWriteIsFastEnough()
	{
		// LIVENESS partner for the dropped-write arm.
		var backend = new ControllableCache();
		var cache = Create(backend);

		await cache.SetAsync("k", [7], new DistributedCacheEntryOptions(), CancellationToken.None);

		backend.Read("k").ShouldBe([7]);
	}

	[Fact]
	public async Task DropTheWrite_WhenTheBackendWriteOutlastsTheDeadline()
	{
		// SAFETY. A cache write that cannot complete costs a later re-execution; it must never surface as
		// an application failure.
		// The backend delay must be longer than ANY plausible scheduling delay, not merely longer than
		// the deadline. This was Deadline * 20 -- about four scaled seconds -- and it asserted a race
		// between two timers: under thread-pool starvation the 200ms deadline callback fired LATER than
		// the four-second backend delay, so the delay completed, the write landed, and the arm failed
		// having observed the behaviour it exists to forbid. Measured: 261ms in isolation, 7s under the
		// full deterministic shard.
		//
		// A write the backend cannot finish inside the test lifetime removes the race entirely: the only
		// way the value can appear now is the decorator genuinely failing to abandon it, which is the
		// defect under test. The arm still completes in milliseconds, because the DEADLINE is what
		// releases the caller.
		var backend = new ControllableCache { SetDelay = TimeSpan.FromMinutes(10) };
		var cache = Create(backend);

		await Should.NotThrowAsync(
			async () => await cache.SetAsync("k", [7], new DistributedCacheEntryOptions(), CancellationToken.None));

		backend.Read("k").ShouldBeNull();
	}

	[Fact]
	public async Task PropagateCancellation_WhenTheCallerCancels()
	{
		// The deadline must not swallow a real caller cancellation, only its own.
		var backend = new ControllableCache { GetDelay = Deadline * 20 };
		var cache = Create(backend);

		using var cts = new CancellationTokenSource();
		await cts.CancelAsync();

		_ = await Should.ThrowAsync<OperationCanceledException>(
			async () => await cache.GetAsync("k", cts.Token));
	}

	[Fact]
	public async Task NotBoundTheBackend_WhenTheDeadlineIsNotPositive()
	{
		// A non-positive deadline means "no bound", not "abandon everything immediately".
		var backend = new ControllableCache { GetDelay = TestTimeouts.Scale(TimeSpan.FromMilliseconds(50)) };
		backend.Store("k", [9]);
		var cache = Create(backend, TimeSpan.Zero);

		var value = await cache.GetAsync("k", CancellationToken.None);

		value.ShouldBe([9]);
	}

	[Fact]
	public async Task PreserveTheBufferSurface_WhenTheBackendSupportsIt()
	{
		// LIVENESS. HybridCache prefers the buffer path when the backend offers it; bounding the backend
		// must not cost that path, or bounding latency would silently cost allocations on every read.
		var backend = new ControllableBufferCache();
		backend.Store("k", [4, 5]);
		var cache = new BufferTimeoutDistributedCache(
			backend, MsOptions.Create(OptionsWith(Deadline)), _meterFactory, NullLogger<TimeoutDistributedCache>.Instance);

		var writer = new ArrayBufferWriter<byte>();
		var found = await cache.TryGetAsync("k", writer, CancellationToken.None);

		found.ShouldBeTrue();
		writer.WrittenSpan.ToArray().ShouldBe([4, 5]);
	}

	[Fact]
	public async Task ReportABufferMiss_WhenTheBufferReadOutlastsTheDeadline()
	{
		// SAFETY partner for the arm above.
		//
		// THE CLOCK IS INJECTED, for the same reason it is injected in
		// ReportAMiss_WhenTheBackendIgnoresCancellationEntirely below, and this arm was converted after it
		// failed for exactly the reason that one documents. It used to let a REAL backend delay of twenty
		// deadlines race a REAL deadline, so the verdict depended on machine load: measured failing after 9s
		// under the full UnitTests-Deterministic shard and passing in 256ms in isolation, with no code change
		// between the two runs.
		//
		// The property under test was never the wall clock. It is that a buffer read is released by the
		// DEADLINE rather than by the backend, and advancing a fake clock asserts precisely that. It also
		// stops the arm passing for the wrong reason on a fast machine, which a real-duration race can do.
		var backend = new ControllableBufferCache { GetDelay = Deadline * 20 };
		backend.Store("k", [4, 5]);
		var timeProvider = new FakeTimeProvider();
		var cache = new BufferTimeoutDistributedCache(
			backend,
			MsOptions.Create(OptionsWith(Deadline)),
			_meterFactory,
			NullLogger<TimeoutDistributedCache>.Instance,
			circuitBreaker: null,
			timeProvider);

		var pending = cache.TryGetAsync("k", new ArrayBufferWriter<byte>(), CancellationToken.None);

		// Entry proves the deadline timer exists, so the advance below cannot be lost.
		await backend.Entered.Task;
		timeProvider.Advance(Deadline + TimeSpan.FromTicks(1));

		var found = await pending;

		found.ShouldBeFalse(
			"a buffer read that outlasts the deadline must be reported as a MISS -- the caller is released by "
			+ "the deadline, not by the backend");
	}

	[Fact]
	public async Task ReportAMiss_WhenTheBackendIgnoresCancellationEntirely()
	{
		// SAFETY, and the one every other timeout arm above cannot prove: every ControllableCache arm
		// passes the CancellationToken to its own Task.Delay, so it correctly unwinds the moment cts.Token
		// fires -- which is NOT how the one distributed-cache backend this framework ships actually
		// behaves. Microsoft.Extensions.Caching.StackExchangeRedis's RedisCache only checks its token
		// BEFORE dispatching the command; StackExchange.Redis's own IDatabase async methods take no
		// CancellationToken at all, so a slow Redis command cannot be aborted once in flight. This fixture
		// (UncooperativeCache) reproduces exactly that: it never observes the token it is handed. Before
		// the WaitAsync fix, a bare `await` on this backend's task would hang for the full delay regardless
		// of the deadline -- this arm is what would have gone RED against that.
		//
		// THE CLOCK IS INJECTED, and that is the whole difference from how this arm used to read. It
		// previously let a real 4-second backend delay race a real 2-second assertion, so a loaded machine
		// failed it -- measured 1 failure in 5 consecutive runs with no code change between them. The
		// property under test was never the wall clock; it is that the caller is released by the DEADLINE
		// rather than by the backend. Advancing a fake clock asserts exactly that and cannot be perturbed
		// by load, which also stops the arm passing for the wrong reason on a fast machine.
		var backend = new UncooperativeCache { GetDelay = Deadline * 20 };
		backend.Store("k", [1, 2, 3]);
		var timeProvider = new FakeTimeProvider();
		var cache = new TimeoutDistributedCache(
			backend,
			MsOptions.Create(OptionsWith(Deadline)),
			_meterFactory,
			NullLogger<TimeoutDistributedCache>.Instance,
			circuitBreaker: null,
			timeProvider);

		var elapsed = Stopwatch.StartNew();
		var pending = cache.GetAsync("k", CancellationToken.None);

		// Wait for the backend to be ENTERED before advancing: the deadline source is created before the
		// operation is invoked, so entry proves the timer exists and the advance cannot be lost.
		await backend.Entered.Task;
		timeProvider.Advance(Deadline + TimeSpan.FromTicks(1));

		var value = await pending;
		elapsed.Stop();

		value.ShouldBeNull("a backend that ignores its own cancellation token must still be bounded by the caller-side deadline");
		elapsed.Elapsed.ShouldBeLessThan(
			backend.GetDelay,
			"the caller must be released when the DEADLINE elapses, not when the uncancellable backend finally returns");
	}

	[Fact]
	public void BeRegisteredAroundAConsumerSuppliedBackend()
	{
		// The decorator is worthless if composition never applies it.
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		_ = services.AddSingleton<IDistributedCache>(new ControllableCache());
		_ = services.AddDispatchCaching(o => o.CacheMode = CacheMode.Distributed);

		using var provider = services.BuildServiceProvider();

		_ = provider.GetRequiredService<IDistributedCache>().ShouldBeOfType<TimeoutDistributedCache>();
	}

	[Fact]
	public void NotStackDecorators_WhenCachingIsRegisteredTwice()
	{
		var services = new ServiceCollection();
		_ = services.AddLogging();
		_ = services.AddMetrics();
		_ = services.AddSingleton<IDistributedCache>(new ControllableCache());
		_ = services.AddDispatchCaching(o => o.CacheMode = CacheMode.Distributed);
		_ = services.AddDispatchCaching(o => o.CacheMode = CacheMode.Distributed);

		using var provider = services.BuildServiceProvider();

		var resolved = provider.GetRequiredService<IDistributedCache>().ShouldBeOfType<TimeoutDistributedCache>();
		resolved.ShouldNotBeNull();
	}

	[Fact]
	public async Task ReleaseTheCallerOnAFakeClockWithoutSpendingTheDeadline()
	{
		// EVERY other arm in this class pays its deadline in wall-clock time, which is why the whole class
		// is environment-sensitive: the margin between a 200ms deadline and a slower-than-expected machine
		// is what decides the result. This arm asserts the same timeout behaviour with the clock injected,
		// so it cannot be affected by machine load at all.
		var backend = new NeverCompletingCache();
		var timeProvider = new FakeTimeProvider();
		var cache = new TimeoutDistributedCache(
			backend,
			MsOptions.Create(OptionsWith(Deadline)),
			_meterFactory,
			NullLogger<TimeoutDistributedCache>.Instance,
			circuitBreaker: null,
			timeProvider);

		var elapsed = Stopwatch.StartNew();
		var pending = cache.GetAsync("k", CancellationToken.None);

		// Wait for the backend to be ENTERED rather than advancing blind: the deadline source is created
		// before the operation is invoked, so entry proves the timer exists and the advance cannot be lost.
		await backend.Entered.Task;
		timeProvider.Advance(Deadline + TimeSpan.FromTicks(1));

		var value = await pending;
		elapsed.Stop();

		value.ShouldBeNull("the deadline elapsed on the injected clock, so the call must degrade to a miss");
		elapsed.Elapsed.ShouldBeLessThan(
			Deadline,
			"the deadline was spent on the fake clock, so this arm must not consume it in wall-clock time");
	}

	/// <summary>
	/// A backend that cannot finish by elapsed time and DOES observe its token, so only the deadline can
	/// end the call and the abandoned execution still faults and reports its real outcome.
	/// </summary>
	/// <remarks>
	/// The gap this fills in the fixture family: <see cref="ControllableCache"/> is token-aware but ends on
	/// a wall-clock delay, so it can win a race against the deadline under load;
	/// <see cref="NeverCompletingCache"/> never ends but ignores the token, so nothing downstream of it
	/// ever faults. An arm asserting both that the deadline won AND that the timeout was reported needs
	/// both properties at once.
	/// </remarks>
	private sealed class DeadlineEndedCache : IDistributedCache
	{
		public byte[]? Get(string key) => null;

		public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
		{
			// Infinite rather than a large finite delay: a number is a race with a longer fuse.
			await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
			return null;
		}

		public void Refresh(string key)
		{
		}

		public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

		public void Remove(string key)
		{
		}

		public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;

		public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
		{
		}

		public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
			=> Task.CompletedTask;
	}

	/// <summary>A backend whose operation never completes, so only the deadline can end the call.</summary>
	private sealed class NeverCompletingCache : IDistributedCache
	{
		public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public byte[]? Get(string key) => null;

		public Task<byte[]?> GetAsync(string key, CancellationToken token = default)
		{
			_ = Entered.TrySetResult();
			return new TaskCompletionSource<byte[]?>().Task;
		}

		public void Refresh(string key)
		{
		}

		public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

		public void Remove(string key)
		{
		}

		public Task RemoveAsync(string key, CancellationToken token = default) => Task.CompletedTask;

		public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
		{
		}

		public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
			=> Task.CompletedTask;
	}

	private static CacheOptions OptionsWith(TimeSpan deadline)
		=> new() { Enabled = true, Behavior = { CacheTimeout = deadline } };

	private TimeoutDistributedCache Create(IDistributedCache backend, TimeSpan? deadline = null)
		=> new(
			backend,
			MsOptions.Create(OptionsWith(deadline ?? Deadline)),
			_meterFactory,
			NullLogger<TimeoutDistributedCache>.Instance);

	private sealed class TestMeterFactory : IMeterFactory
	{
		private readonly List<Meter> _meters = [];

		public Meter Create(MeterOptions options)
		{
			var meter = new Meter(options);
			_meters.Add(meter);
			return meter;
		}

		public void Dispose()
		{
			foreach (var meter in _meters)
			{
				meter.Dispose();
			}

			_meters.Clear();
		}
	}

	/// <summary>A backend whose latency the test controls.</summary>
	private class ControllableCache : IDistributedCache
	{
		private readonly Dictionary<string, byte[]> _store = [];

		/// <summary>
		/// Completes when the backend has been entered, so a test driving an injected clock can advance it
		/// only once the deadline timer provably exists. Mirrors the signal <see cref="NeverCompletingCache"/>
		/// and <see cref="UncooperativeCache"/> already expose.
		/// </summary>
		public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public TimeSpan GetDelay { get; init; }

		public TimeSpan SetDelay { get; init; }

		public void Store(string key, byte[] value)
		{
			lock (_store)
			{
				_store[key] = value;
			}
		}

		public byte[]? Read(string key)
		{
			lock (_store)
			{
				return _store.TryGetValue(key, out var v) ? v : null;
			}
		}

		public byte[]? Get(string key) => Read(key);

		public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
		{
			_ = Entered.TrySetResult();

			if (GetDelay > TimeSpan.Zero)
			{
				await Task.Delay(GetDelay, token).ConfigureAwait(false);
			}

			return Read(key);
		}

		public void Refresh(string key)
		{
		}

		public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

		public void Remove(string key)
		{
			lock (_store)
			{
				_ = _store.Remove(key);
			}
		}

		public Task RemoveAsync(string key, CancellationToken token = default)
		{
			Remove(key);
			return Task.CompletedTask;
		}

		public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => Store(key, value);

		public async Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
		{
			if (SetDelay > TimeSpan.Zero)
			{
				await Task.Delay(SetDelay, token).ConfigureAwait(false);
			}

			Store(key, value);
		}
	}

	/// <summary>
	/// A backend that NEVER observes the <see cref="CancellationToken"/> it is handed, matching how the real
	/// shipped Redis backend (<c>Microsoft.Extensions.Caching.StackExchangeRedis</c>) behaves once a command
	/// is in flight -- unlike <see cref="ControllableCache"/>, whose delay is itself cancellable and so
	/// cannot expose a decorator that only works when the backend cooperates.
	/// </summary>
	private sealed class UncooperativeCache : IDistributedCache
	{
		private readonly Dictionary<string, byte[]> _store = [];

		/// <summary>Signals that the backend call has been entered, so a fake-clock advance cannot be lost.</summary>
		public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public TimeSpan GetDelay { get; init; }

		public void Store(string key, byte[] value)
		{
			lock (_store)
			{
				_store[key] = value;
			}
		}

		public byte[]? Get(string key)
		{
			lock (_store)
			{
				return _store.TryGetValue(key, out var v) ? v : null;
			}
		}

		public async Task<byte[]?> GetAsync(string key, CancellationToken token = default)
		{
			_ = Entered.TrySetResult();

			// Deliberately CancellationToken.None: the delay itself is not cancellable, reproducing a
			// command already dispatched to a server that does not accept a token.
			if (GetDelay > TimeSpan.Zero)
			{
				// delay-ok: SIMULATED WORK in a fake backend, and being uncancellable IS the property under
				// test -- this reproduces a Redis command already dispatched to a server that accepts no
				// token. The duration is expressed relative to the deadline (Deadline * 20), never as an
				// absolute wall-clock number, and the arm that uses it injects a FakeTimeProvider: the
				// decorator's deadline fires on the fake clock, so the test never waits for this to elapse
				// and load cannot perturb it. The two cancellable siblings on this same fixture pattern are
				// already acknowledged in task-delay-syncwait.baseline.txt.
				await Task.Delay(GetDelay, CancellationToken.None).ConfigureAwait(false); // delay-ok: see above
			}

			return Get(key);
		}

		public void Refresh(string key)
		{
		}

		public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

		public void Remove(string key)
		{
			lock (_store)
			{
				_ = _store.Remove(key);
			}
		}

		public Task RemoveAsync(string key, CancellationToken token = default)
		{
			Remove(key);
			return Task.CompletedTask;
		}

		public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => Store(key, value);

		public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
		{
			Store(key, value);
			return Task.CompletedTask;
		}
	}

	/// <summary>A backend that also offers the buffer surface.</summary>
	private sealed class ControllableBufferCache : ControllableCache, IBufferDistributedCache
	{
		public bool TryGet(string key, IBufferWriter<byte> destination)
		{
			var value = Read(key);
			if (value is null)
			{
				return false;
			}

			destination.Write(value);
			return true;
		}

		public async ValueTask<bool> TryGetAsync(string key, IBufferWriter<byte> destination, CancellationToken token = default)
		{
			// ANNOUNCE ENTRY before delaying. The byte-array path on the base class already does this, and a
			// deadline arm driving a FAKE clock needs it: the deadline timer is created before the backend is
			// invoked, so advancing the clock before entry can be lost and the arm then waits on a timer that
			// was never armed. Waiting for this signal is what makes the advance deterministic.
			_ = Entered.TrySetResult();

			if (GetDelay > TimeSpan.Zero)
			{
				await Task.Delay(GetDelay, token).ConfigureAwait(false);
			}

			return TryGet(key, destination);
		}

		public void Set(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options)
			=> Store(key, value.ToArray());

		public async ValueTask SetAsync(string key, ReadOnlySequence<byte> value, DistributedCacheEntryOptions options, CancellationToken token = default)
		{
			if (SetDelay > TimeSpan.Zero)
			{
				await Task.Delay(SetDelay, token).ConfigureAwait(false);
			}

			Store(key, value.ToArray());
		}
	}
	[Fact]
	public async Task ReportABackendTimeoutToTheCircuitBreaker()
	{
		// SAFETY, and the reason this arm exists: bounding a backend call converts a slow backend into an
		// ordinary cache miss, which is INVISIBLE above this decorator. GetOrCreateAsync returns normally,
		// so the middleware cannot tell a healthy backend from a dead one. If the decorator does not report
		// the timeout, nothing does: the breaker stays closed forever, every request pays the deadline on
		// both the read and the write, and nothing is ever cached.
		//
		// Polled, not asserted immediately: the caller is now released via WaitAsync's own abandon race
		// against the SAME cts.Token the backend observes, so for a token-cooperative backend (this fake)
		// the caller can resume before ExecuteAsync's catch block finishes recording the failure. The
		// abandoned execution still runs to completion and reports its real outcome -- it is eventually
		// consistent, not lost -- which is exactly the tradeoff the fix documents on TimeoutDistributedCache.
		// THE FIXTURE CANNOT FINISH BY ELAPSED TIME, AND THAT IS LOAD-BEARING FOR THE SAFETY ASSERTION
		// BELOW. This used to be a ControllableCache with GetDelay = Deadline * 20, which makes the
		// premise "the backend always misses the deadline" a WALL-CLOCK RACE rather than a fact: both the
		// deadline timer and the backend's Task.Delay run on the system clock, so a host stall long enough
		// to co-delay the 200ms-scaled deadline past the 4s-scaled backend delay lets the backend RETURN a
		// value -- at which point Successes is incremented correctly and the arm fails for a reason that is
		// not a defect. Measured: 272ms locally over five runs and 655ms with the CI timeout multiplier,
		// against 8s on the CI host that failed it, which is Deadline * 20 rather than the deadline.
		//
		// A backend that only ever ends via its token removes the race outright: no amount of host stall
		// can make it produce a value, so Successes == 0 is structural here rather than probable. It must
		// still OBSERVE the token -- NeverCompletingCache does not, and with it the abandoned execution
		// would never fault, never record, and the liveness half below would hang on a signal that cannot
		// arrive.
		var breaker = new RecordingCircuitBreaker();
		var backend = new DeadlineEndedCache();
		var cache = CreateWithBreaker(backend, breaker);

		_ = await cache.GetAsync("k", CancellationToken.None);

		// AWAIT THE EVENT, NEVER THE CLOCK. The abandoned execution records its failure after the caller
		// has already resumed, so this is genuinely asynchronous -- but it is not genuinely TIMED. Earlier
		// versions polled the counter inside a window derived from the backend delay, which makes the arm a
		// race against machine load: it passed in isolation in milliseconds and failed under full-suite load
		// after sixteen seconds. The breaker now completes a signal when it records, so this wait finishes
		// the instant the event happens, however loaded the machine.
		//
		// SAFETY FIRST, AND IT NEEDS NO BOUND. This assertion is decidable at any sampling instant, so it is
		// read before anything that can time out: Successes is incremented only when the backend operation
		// RETURNS a value, and a backend whose Task.Delay has been cancelled cannot return one. This is the
		// arm that catches the defect that matters -- a decorator reporting a timed-out operation as healthy,
		// which holds the breaker closed against a backend failing every request.
		breaker.Successes.ShouldBe(
			0,
			"a timed-out operation must never be reported as healthy; doing so holds the breaker closed "
			+ "against a backend that is failing every request");

		// LIVENESS, and this half is irreducibly eventual. WaitAsync ABANDONS the inner execution rather than
		// cancelling it, so the caller's resumption and the abandoned continuation's recording are two
		// independent continuations off one token with no happens-before edge between them. No clock -- fake
		// or real -- creates that edge, which is why the five fake-clock arms above this one cannot be the
		// pattern here: their only nondeterminism was the clock, and this arm's is the scheduler.
		//
		// So the bound is a hang guard and nothing else: it converts "the signal never arrives" into a named
		// failure instead of a stalled suite. It must never decide a safety property -- that is the assertion
		// above, which has already run.
		var pendingAtEntry = ThreadPool.PendingWorkItemCount;
		var completedAtEntry = ThreadPool.CompletedWorkItemCount;
		var waited = Stopwatch.StartNew();

		try
		{
			await breaker.FailureRecorded.WaitAsync(TestTimeouts.LivenessGuard).ConfigureAwait(false); // liveness-ok: a hang guard, never read as a safety property -- see TestTimeouts.LivenessGuard
		}
		catch (TimeoutException)
		{
			// NON-DESTRUCTIVE EXPIRY. A bound that cannot distinguish STARVED from BROKEN converts a defect
			// into a non-finding, and that is exactly how this arm wasted a release verification: it failed
			// at 36s against a 30s bound and read as a flake. So expiry re-reads the invariants that are
			// still decidable and prints the thread-pool census that discriminates the two causes.
			var pendingNow = ThreadPool.PendingWorkItemCount;
			var completedDelta = ThreadPool.CompletedWorkItemCount - completedAtEntry;

			breaker.Successes.ShouldBe(
				0,
				"the signal did not arrive in time, but safety must still hold: no timed-out operation may "
				+ "have been reported as healthy");

			breaker.FailureRecorded.IsCompleted.ShouldBeTrue(
				$"a backend that missed its deadline is unhealthy, and this decorator is the only component "
				+ $"that can observe it -- above here the timeout looks like a cache miss. No report arrived "
				+ $"in {waited.Elapsed.TotalSeconds:F1}s (guard {TestTimeouts.LivenessGuard.TotalSeconds:F0}s, "
				+ $"flat and unscaled). Thread pool: pending {pendingAtEntry} -> {pendingNow}, completed "
				+ $"+{completedDelta}, threads {ThreadPool.ThreadCount}, failures recorded {breaker.Failures}. "
				+ $"READ IT LIKE THIS -- a large pending count with a rising completed count means this host "
				+ $"was STARVED and the bound is the problem; pending near zero with a static completed count "
				+ $"means nothing is queued, so nothing is coming, and the decorator's reporting path is "
				+ $"genuinely broken.");
		}

		// SAMPLING LIMIT, stated rather than left to be discovered: "exactly one" is not decidable here. A
		// decorator that reported the same timeout twice would do so on a second, later continuation, which
		// is unordered with respect to this instant by the very abandonment described above. What this
		// assertion establishes is that one report had arrived by the time the signal completed; closing the
		// gap needs quiescence (a controlled scheduler pumped to idle), not a longer wait.
		breaker.Failures.ShouldBe(
			1,
			"exactly one failure, so a decorator that reported the same timeout twice is caught as well");
	}

	[Fact]
	public async Task ReportAHealthyBackendToTheCircuitBreaker()
	{
		// LIVENESS. Without this arm, a decorator that reported failure unconditionally -- or never
		// reported success -- would satisfy the safety arm above while latching the breaker open and
		// disabling caching permanently.
		var breaker = new RecordingCircuitBreaker();
		var backend = new ControllableCache();
		var cache = CreateWithBreaker(backend, breaker);

		_ = await cache.GetAsync("k", CancellationToken.None);

		breaker.Successes.ShouldBe(1, "a backend that answered within its deadline is healthy");
		breaker.Failures.ShouldBe(0, "a healthy backend must not be reported as failing");
	}

	[Fact]
	public async Task NotReportToTheCircuitBreakerWhenItIsDisabled()
	{
		// The breaker is opt-in. A composition that has not enabled it must not be driven by cache traffic.
		var breaker = new RecordingCircuitBreaker();
		var backend = new ControllableCache { GetDelay = Deadline * 20 };
		var options = OptionsWith(Deadline);
		options.Resilience.CircuitBreaker.Enabled = false;
		var cache = new TimeoutDistributedCache(
			backend, MsOptions.Create(options), _meterFactory, NullLogger<TimeoutDistributedCache>.Instance, breaker);

		_ = await cache.GetAsync("k", CancellationToken.None);

		breaker.Failures.ShouldBe(0, "the breaker is disabled, so nothing may be recorded against it");
		breaker.Successes.ShouldBe(0, "the breaker is disabled, so nothing may be recorded against it");
	}

	private TimeoutDistributedCache CreateWithBreaker(IDistributedCache backend, ICircuitBreakerPolicy breaker)
	{
		var options = OptionsWith(Deadline);
		options.Resilience.CircuitBreaker.Enabled = true;
		return new TimeoutDistributedCache(
			backend, MsOptions.Create(options), _meterFactory, NullLogger<TimeoutDistributedCache>.Instance, breaker);
	}

	/// <summary>A backend that always misses the deadline, for the registration-wiring arm.</summary>
	private sealed class SlowBackendForWiring : ControllableCache
	{
		public SlowBackendForWiring() => GetDelay = TestTimeouts.Scale(TimeSpan.FromSeconds(30));
	}

	/// <summary>Records what the decorator reports, so the reporting itself can be asserted.</summary>
	/// <summary>
	/// A breaker that counts what it was asked to execute.
	/// </summary>
	/// <remarks>
	/// This fixture used to do the opposite: it counted out-of-band outcome reports and threw from
	/// ExecuteAsync, which locked in a decorator that reported outcomes beside the breaker instead of
	/// running through it. That is the shape that left the Polly-backed breaker unable to open. The
	/// contract now carries no out-of-band recorder at all, so execution is the only thing to count.
	/// </remarks>
	private sealed class RecordingCircuitBreaker : ICircuitBreakerPolicy
	{
		// Interlocked, not ++, and a signal rather than a pollable flag. Both are required and for the same
		// reason: the execution that records a timeout is ABANDONED by the caller, so it finishes on another
		// thread after the test has resumed. `++` on a plain int is a read-modify-write that can lose a
		// concurrent increment, and a test that spins on a property is waiting on the clock rather than on
		// the event -- which is why the arm below used to fail under full-suite load and pass in isolation.
		private int _successes;
		private int _failures;
		private TaskCompletionSource _failureRecorded =
			new(TaskCreationOptions.RunContinuationsAsynchronously);

		public int Successes => Volatile.Read(ref _successes);

		public int Failures => Volatile.Read(ref _failures);

		/// <summary>Completes when a failure has been recorded. Await this instead of polling the counter.</summary>
		public Task FailureRecorded => Volatile.Read(ref _failureRecorded).Task;

		public CircuitState State => CircuitState.Closed;

		public Task ResetAsync(CancellationToken cancellationToken)
		{
			_ = Interlocked.Exchange(ref _successes, 0);
			_ = Interlocked.Exchange(ref _failures, 0);
			_ = Interlocked.Exchange(
				ref _failureRecorded,
				new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
			return Task.CompletedTask;
		}

		private void RecordFailure()
		{
			_ = Interlocked.Increment(ref _failures);

			// TrySet, because a later failure must not fault an already-completed signal.
			_ = Volatile.Read(ref _failureRecorded).TrySetResult();
		}


		public async Task<TResult> ExecuteAsync<TResult>(
			Func<CancellationToken, Task<TResult>> operation,
			Func<TResult, bool> isFailure,
			CancellationToken cancellationToken)
		{
			try
			{
				var result = await operation(cancellationToken).ConfigureAwait(false);

				if (isFailure(result))
				{
					RecordFailure();
				}
				else
				{
					_ = Interlocked.Increment(ref _successes);
				}

				return result;
			}
			catch
			{
				RecordFailure();
				throw;
			}
		}

		public async Task<TResult> ExecuteAsync<TResult>(
			Func<CancellationToken, Task<TResult>> operation,
			CancellationToken cancellationToken)
		{
			try
			{
				var result = await operation(cancellationToken).ConfigureAwait(false);
				_ = Interlocked.Increment(ref _successes);
				return result;
			}
			catch
			{
				RecordFailure();
				throw;
			}
		}
	}

}
