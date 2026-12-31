//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.SqlServer.XEvent.XELite;
using Microsoft.SqlTools.ServiceLayer.Profiler;
using Microsoft.SqlTools.ServiceLayer.Profiler.Contracts;
using NUnit.Framework;

namespace Microsoft.SqlTools.ServiceLayer.UnitTests.Profiler
{
    /// <summary>
    /// Each live event reaches each viewer exactly once.
    /// </summary>
    public class ProfilerSessionMonitorTests
    {
        private const string ViewerId = "profiler_uri";

        /// <summary>
        /// Creating a session and then starting it registers the same viewer twice
        /// (HandleCreateXEventSessionRequest, then HandleStartProfilingRequest).
        /// </summary>
        [Test]
        public void Registering_the_same_viewer_twice_delivers_each_event_once()
        {
            var events = Enumerable.Range(0, 3).Select(i => NewEvent("sql_batch_completed", i)).ToList();
            var fetcher = new TestLiveEventFetcher(events, delayBetweenEvents: TimeSpan.FromMilliseconds(50), keepStreamOpen: true);
            var session = new LiveStreamXEventSession(() => fetcher, new SessionId("create_then_start"));

            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener();
            monitor.AddSessionListener(listener);

            monitor.StartMonitoringSession(ViewerId, session);
            monitor.StartMonitoringSession(ViewerId, session);

            try
            {
                Assert.That(listener.WaitForCount(ViewerId, 3, TimeSpan.FromSeconds(5)), Is.True, "all 3 events should arrive");
                // give a duplicate delivery time to show up
                Thread.Sleep(300);
                Assert.That(listener.Count(ViewerId), Is.EqualTo(3), "each event should reach the viewer once");
                Assert.That(listener.DistinctCount(ViewerId), Is.EqualTo(3));
            }
            finally
            {
                session.Stop();
            }
        }

        /// <summary>
        /// A viewer that starts watching another XEvent session no longer gets the first session's events.
        /// </summary>
        [Test]
        public void Viewer_moved_to_another_session_stops_getting_the_old_sessions_events()
        {
            var oldFetcher = new TestLiveEventFetcher(
                new[] { NewEvent("old_session_event", 0) },
                delayBetweenEvents: TimeSpan.FromMilliseconds(200),
                keepStreamOpen: true);
            var newFetcher = new TestLiveEventFetcher(
                new[] { NewEvent("new_session_event", 1) },
                delayBetweenEvents: TimeSpan.FromMilliseconds(50),
                keepStreamOpen: true);
            var oldSession = new LiveStreamXEventSession(() => oldFetcher, new SessionId("old_session"));
            var newSession = new LiveStreamXEventSession(() => newFetcher, new SessionId("new_session"));

            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener();
            monitor.AddSessionListener(listener);

            monitor.StartMonitoringSession(ViewerId, oldSession);
            monitor.StartMonitoringSession(ViewerId, newSession);

            try
            {
                Assert.That(listener.WaitForCount(ViewerId, 1, TimeSpan.FromSeconds(5)), Is.True, "the new session's event should arrive");
                // the old session's event is due at about 200 ms
                Thread.Sleep(500);
                Assert.That(listener.Names(ViewerId), Is.EqualTo(new[] { "new_session_event" }));
            }
            finally
            {
                oldSession.Stop();
                newSession.Stop();
            }
        }

        /// <summary>
        /// A session can end while one of its viewers moves to another session. Every viewer of the ended
        /// session is still told once, and the session is removed.
        /// </summary>
        [Test]
        public void Viewer_moving_while_its_session_ends_does_not_interrupt_the_cleanup()
        {
            const string otherViewerId = "other_profiler_uri";
            var endedFetcher = new TestLiveEventFetcher(
                new[] { NewEvent("ended_session_event", 0) },
                delayBetweenEvents: TimeSpan.FromMilliseconds(200));
            var newFetcher = new TestLiveEventFetcher(
                new[] { NewEvent("new_session_event", 1) },
                delayBetweenEvents: TimeSpan.FromMilliseconds(50),
                keepStreamOpen: true);
            var endedSession = new LiveStreamXEventSession(() => endedFetcher, new SessionId("ended_session"));
            var newSession = new LiveStreamXEventSession(() => newFetcher, new SessionId("new_session"));

            var monitor = new ProfilerSessionMonitor();
            Task move = null;
            var listener = new CountingListener
            {
                // Start the move from another thread while the ended session's viewers are being told.
                // The move may finish now or wait for the cleanup, so don't wait for it for long.
                OnFirstStop = () =>
                {
                    move = Task.Run(() => monitor.StartMonitoringSession(ViewerId, newSession));
                    move.Wait(TimeSpan.FromMilliseconds(500));
                }
            };
            monitor.AddSessionListener(listener);

            monitor.StartMonitoringSession(ViewerId, endedSession);
            monitor.StartMonitoringSession(otherViewerId, endedSession);

            try
            {
                Assert.That(
                    SpinWait.SpinUntil(() => listener.StoppedViewers.Length >= 2, TimeSpan.FromSeconds(5)),
                    Is.True,
                    "both viewers should be told that the session ended");
                Assert.That(move.Wait(TimeSpan.FromSeconds(5)), Is.True, "the move should finish");
                Assert.That(listener.StoppedViewers, Is.EqualTo(new[] { ViewerId, otherViewerId }));
                Assert.That(monitor.StopMonitoringSession(otherViewerId, out _), Is.False, "the ended session should be removed");
                Assert.That(
                    SpinWait.SpinUntil(() => listener.Names(ViewerId).Contains("new_session_event"), TimeSpan.FromSeconds(5)),
                    Is.True,
                    "the moved viewer should get the new session's event");
            }
            finally
            {
                endedSession.Stop();
                newSession.Stop();
            }
        }

        /// <summary>
        /// An event that arrives while the processing loop is finishing must not wait for the next event.
        /// The fetcher sends one event at a time and waits for the viewer to get it before sending the next,
        /// so a stranded event stops the whole run.
        /// </summary>
        [Test]
        public void Event_arriving_as_processing_finishes_is_still_delivered()
        {
            const int rounds = 2000;
            var listener = new CountingListener();
            var fetcher = new LockstepFetcher(rounds, () => listener.Count(ViewerId), TimeSpan.FromSeconds(2));
            var session = new LiveStreamXEventSession(() => fetcher, new SessionId("lockstep"));

            var monitor = new ProfilerSessionMonitor();
            monitor.AddSessionListener(listener);
            monitor.StartMonitoringSession(ViewerId, session);

            try
            {
                Assert.That(fetcher.Finished.Wait(TimeSpan.FromSeconds(60)), Is.True, "the fetcher should finish");
                Assert.That(fetcher.StrandedAt, Is.Null, $"event {fetcher.StrandedAt} was not delivered until another event arrived");
                Assert.That(listener.Count(ViewerId), Is.EqualTo(rounds));
                Assert.That(listener.DistinctCount(ViewerId), Is.EqualTo(rounds));
            }
            finally
            {
                session.Stop();
            }
        }

        private static TestXEvent NewEvent(string name, int sequence)
        {
            return new TestXEvent(
                name,
                DateTimeOffset.Now,
                new Dictionary<string, object> { { "batch_text", $"SELECT {sequence}" } },
                new Dictionary<string, object> { { "event_sequence", sequence } });
        }

        /// <summary>
        /// Sends one event, then waits until the viewer has it before sending the next.
        /// </summary>
        private sealed class LockstepFetcher : IXEventFetcher
        {
            private readonly int rounds;
            private readonly Func<int> delivered;
            private readonly TimeSpan perEventTimeout;

            public ManualResetEventSlim Finished { get; } = new ManualResetEventSlim();

            public int? StrandedAt { get; private set; }

            public LockstepFetcher(int rounds, Func<int> delivered, TimeSpan perEventTimeout)
            {
                this.rounds = rounds;
                this.delivered = delivered;
                this.perEventTimeout = perEventTimeout;
            }

            public Task ReadEventStream(HandleXEvent eventCallback, CancellationToken cancellationToken)
            {
                return Task.Run(async () =>
                {
                    try
                    {
                        for (int i = 0; i < rounds; i++)
                        {
                            await eventCallback(NewEvent("sql_batch_completed", i));
                            var watch = Stopwatch.StartNew();
                            while (delivered() < i + 1)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                if (watch.Elapsed > perEventTimeout)
                                {
                                    StrandedAt = i;
                                    return;
                                }
                                Thread.SpinWait(20);
                            }
                        }
                    }
                    finally
                    {
                        Finished.Set();
                    }
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }, cancellationToken);
            }

            public Task ReadEventStream(HandleMetadata metadataCallback, HandleXEvent eventCallback, CancellationToken cancellationToken)
            {
                return ReadEventStream(eventCallback, cancellationToken);
            }
        }

        private sealed class CountingListener : IProfilerSessionListener
        {
            private readonly ConcurrentDictionary<string, ConcurrentQueue<ProfilerEvent>> events = new();
            private readonly ConcurrentQueue<string> stoppedViewers = new();

            public Action OnFirstStop { get; init; }

            public string[] StoppedViewers => stoppedViewers.ToArray();

            public void EventsAvailable(string sessionId, List<ProfilerEvent> newEvents)
            {
                var queue = events.GetOrAdd(sessionId, _ => new ConcurrentQueue<ProfilerEvent>());
                foreach (var e in newEvents)
                {
                    queue.Enqueue(e);
                }
            }

            public void SessionStopped(string viewerId, SessionId sessionId, string errorMessage)
            {
                stoppedViewers.Enqueue(viewerId);
                if (stoppedViewers.Count == 1)
                {
                    OnFirstStop?.Invoke();
                }
            }

            public int Count(string viewerId) => events.TryGetValue(viewerId, out var q) ? q.Count : 0;

            public int DistinctCount(string viewerId) =>
                events.TryGetValue(viewerId, out var q) ? q.Select(e => e.EventSequence).Distinct().Count() : 0;

            public string[] Names(string viewerId) =>
                events.TryGetValue(viewerId, out var q) ? q.Select(e => e.Name).ToArray() : Array.Empty<string>();

            public bool WaitForCount(string viewerId, int count, TimeSpan timeout)
            {
                var watch = Stopwatch.StartNew();
                while (Count(viewerId) < count)
                {
                    if (watch.Elapsed > timeout)
                    {
                        return false;
                    }
                    Thread.Sleep(10);
                }
                return true;
            }
        }
    }
}
