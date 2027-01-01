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
            bool moved = false;
            var listener = new CountingListener
            {
                // The listener waits for another thread to move the viewer, so the monitor must not block that thread
                OnFirstStop = () => moved = Task.Run(() => monitor.StartMonitoringSession(ViewerId, newSession)).Wait(TimeSpan.FromSeconds(5))
            };
            monitor.AddSessionListener(listener);

            monitor.StartMonitoringSession(ViewerId, endedSession);
            monitor.StartMonitoringSession(otherViewerId, endedSession);

            try
            {
                Assert.That(
                    SpinWait.SpinUntil(() => listener.StoppedViewers.Length >= 2, TimeSpan.FromSeconds(10)),
                    Is.True,
                    "both viewers should be told that the session ended");
                Assert.That(moved, Is.True, "the move should finish while the listener waits for it");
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
        /// A listener can move its viewer to another session while it is being told that the old one ended.
        /// A second listener is still told about every viewer.
        /// </summary>
        [Test]
        public void Listener_moving_its_viewer_when_the_session_ends_does_not_interrupt_the_cleanup()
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
            var listener = new CountingListener
            {
                OnFirstStop = () => monitor.StartMonitoringSession(ViewerId, newSession)
            };
            var secondListener = new CountingListener();
            monitor.AddSessionListener(listener);
            monitor.AddSessionListener(secondListener);

            monitor.StartMonitoringSession(ViewerId, endedSession);
            monitor.StartMonitoringSession(otherViewerId, endedSession);

            try
            {
                Assert.That(
                    SpinWait.SpinUntil(() => listener.Names(ViewerId).Contains("new_session_event"), TimeSpan.FromSeconds(5)),
                    Is.True,
                    "the moved viewer should get the new session's event");
                Assert.That(listener.StoppedViewers, Is.EqualTo(new[] { ViewerId, otherViewerId }));
                Assert.That(secondListener.StoppedViewers, Is.EqualTo(new[] { ViewerId, otherViewerId }));
                Assert.That(monitor.StopMonitoringSession(otherViewerId, out _), Is.False, "the ended session should be removed");
            }
            finally
            {
                endedSession.Stop();
                newSession.Stop();
            }
        }

        /// <summary>
        /// A stream can send an event and report its end after its session was stopped and a new session started
        /// with the same id. Neither must reach the new session's viewer.
        /// </summary>
        [Test]
        public void Removed_session_does_not_affect_a_new_session_with_the_same_id()
        {
            var oldFetcher = new TestLiveEventFetcher(
                new[] { NewEvent("old_stream_event", 0) },
                delayBetweenEvents: TimeSpan.FromMilliseconds(200));
            var newFetcher = new TestLiveEventFetcher(
                new[] { NewEvent("new_stream_event", 1) },
                delayBetweenEvents: TimeSpan.FromMilliseconds(600),
                keepStreamOpen: true);
            var oldSession = new LiveStreamXEventSession(() => oldFetcher, new SessionId("same_session"));
            var newSession = new LiveStreamXEventSession(() => newFetcher, new SessionId("same_session"));

            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener();
            monitor.AddSessionListener(listener);

            monitor.StartMonitoringSession(ViewerId, oldSession);
            Assert.That(monitor.StopMonitoringSession(ViewerId, out _), Is.True, "the old session should be removed");
            monitor.StartMonitoringSession(ViewerId, newSession);

            try
            {
                // the old stream ends at about 200 ms, before the new session's event
                Assert.That(
                    SpinWait.SpinUntil(() => listener.Names(ViewerId).Contains("new_stream_event"), TimeSpan.FromSeconds(5)),
                    Is.True,
                    "the new session's event should arrive");
                Assert.That(listener.Names(ViewerId), Is.EqualTo(new[] { "new_stream_event" }));
                Assert.That(listener.StoppedViewers, Is.Empty);
            }
            finally
            {
                oldSession.Stop();
                newSession.Stop();
            }
        }

        /// <summary>
        /// A listener can start a new session with the same id while it is being told that the old one ended.
        /// The new session stays, and its events come after the old session's end.
        /// </summary>
        [Test]
        public void Listener_restarting_the_same_id_when_the_session_ends_keeps_the_new_session()
        {
            var endedSession = new ManualSession("same_session");
            var newSession = new ManualSession("same_session");
            var monitor = new ProfilerSessionMonitor();
            var calls = new ConcurrentQueue<string>();
            monitor.AddSessionListener(new CountingListener
            {
                OnFirstStop = () =>
                {
                    monitor.StartMonitoringSession(ViewerId, newSession);
                    newSession.Send("new_event");
                    // give the event time to overtake the second listener's call
                    Thread.Sleep(200);
                }
            });
            monitor.AddSessionListener(new CountingListener
            {
                OnFirstStop = () => calls.Enqueue("stopped"),
                OnEvent = (_, name) => calls.Enqueue(name)
            });
            monitor.StartMonitoringSession(ViewerId, endedSession);

            endedSession.End();

            Assert.That(SpinWait.SpinUntil(() => calls.Contains("new_event"), TimeSpan.FromSeconds(5)), Is.True, "the new session's event should arrive");
            Assert.That(calls, Is.EqualTo(new[] { "stopped", "new_event" }));
            Assert.That(monitor.StopMonitoringSession(ViewerId, out ProfilerSession stopped), Is.True);
            Assert.That(stopped.XEventSession, Is.SameAs(newSession));
        }

        /// <summary>
        /// While one viewer gets a batch of events, its listener can give the next viewer another session: one with
        /// another id, or a new one with the same id. The next viewer no longer gets the old session's batch, and a
        /// viewer after it still does unless the session was stopped.
        /// </summary>
        [TestCase("another_session")]
        [TestCase("same_session")]
        public void Listener_moving_the_next_viewer_during_a_batch_keeps_the_batch_from_it(string newSessionId)
        {
            const string nextViewerId = "next_profiler_uri";
            const string lastViewerId = "last_profiler_uri";
            var oldSession = new ManualSession("same_session");
            var newSession = new ManualSession(newSessionId);
            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener
            {
                OnEvent = (viewerId, name) =>
                {
                    if (viewerId == ViewerId && name == "old_event")
                    {
                        if (newSession.Id.Equals(oldSession.Id))
                        {
                            monitor.StopMonitoringSession(ViewerId, out _);
                        }
                        monitor.StartMonitoringSession(nextViewerId, newSession);
                        newSession.Send("new_event");
                    }
                }
            };
            monitor.AddSessionListener(listener);
            monitor.StartMonitoringSession(ViewerId, oldSession);
            monitor.StartMonitoringSession(nextViewerId, oldSession);
            monitor.StartMonitoringSession(lastViewerId, oldSession);

            oldSession.Send("old_event");

            Assert.That(listener.WaitForCount(nextViewerId, 1, TimeSpan.FromSeconds(5)), Is.True, "the new session's event should arrive");
            Thread.Sleep(100);
            Assert.That(listener.Names(nextViewerId), Is.EqualTo(new[] { "new_event" }));
            Assert.That(listener.Count(lastViewerId), Is.EqualTo(newSession.Id.Equals(oldSession.Id) ? 0 : 1));
        }

        /// <summary>
        /// A paused viewer gets no events, and the other viewers of its session still do.
        /// </summary>
        [Test]
        public void Paused_viewer_gets_no_events()
        {
            const string pausedViewerId = "paused_profiler_uri";
            var session = new ManualSession("session");
            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener();
            monitor.AddSessionListener(listener);
            monitor.StartMonitoringSession(pausedViewerId, session);
            monitor.StartMonitoringSession(ViewerId, session);
            monitor.PauseViewer(pausedViewerId, out _);

            session.Send("event");

            Assert.That(listener.WaitForCount(ViewerId, 1, TimeSpan.FromSeconds(5)), Is.True, "the other viewer should get the event");
            Assert.That(listener.Count(pausedViewerId), Is.Zero);
        }

        /// <summary>
        /// A listener can add a viewer to a session while it gets a batch of that session's events.
        /// </summary>
        [Test]
        public void Listener_adding_a_viewer_during_a_batch_does_not_interrupt_the_batch()
        {
            const string nextViewerId = "next_profiler_uri";
            var session = new ManualSession("session");
            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener
            {
                OnEvent = (viewerId, _) =>
                {
                    if (viewerId == ViewerId)
                    {
                        monitor.StartMonitoringSession("added_profiler_uri", session);
                    }
                }
            };
            monitor.AddSessionListener(listener);
            monitor.StartMonitoringSession(ViewerId, session);
            monitor.StartMonitoringSession(nextViewerId, session);

            session.Send("event");

            Assert.That(listener.WaitForCount(nextViewerId, 1, TimeSpan.FromSeconds(5)), Is.True, "the next viewer should get the event");
        }

        /// <summary>
        /// Events that arrive while earlier ones are being read are neither lost nor reordered.
        /// </summary>
        [Test]
        public void Events_arriving_while_the_buffer_is_read_are_all_delivered_in_order()
        {
            const int count = 500_000;
            var session = new ManualSession("busy_session");
            var monitor = new ProfilerSessionMonitor();
            int delivered = 0;
            int outOfOrder = 0;
            monitor.AddSessionListener(new CountingListener
            {
                OnEvent = (_, name) =>
                {
                    if (name != delivered.ToString())
                    {
                        outOfOrder++;
                    }
                    Interlocked.Increment(ref delivered);
                }
            });
            monitor.StartMonitoringSession(ViewerId, session);

            for (int i = 0; i < count; i++)
            {
                session.Send(i.ToString());
            }

            SpinWait.SpinUntil(() => Volatile.Read(ref delivered) >= count, TimeSpan.FromSeconds(10));
            Assert.That(delivered, Is.EqualTo(count));
            Assert.That(outOfOrder, Is.Zero);
        }

        /// <summary>
        /// An event, or the end of the stream, that arrives while a listener fails is still delivered.
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public void Activity_arriving_while_a_listener_fails_is_still_delivered(bool streamEnds)
        {
            var session = new ManualSession("failing_listener");
            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener
            {
                OnEvent = (_, name) =>
                {
                    if (name == "first_event")
                    {
                        if (streamEnds)
                        {
                            session.End();
                        }
                        else
                        {
                            session.Send("second_event");
                        }
                        throw new InvalidOperationException("listener failed");
                    }
                }
            };
            monitor.AddSessionListener(listener);
            monitor.StartMonitoringSession(ViewerId, session);

            session.Send("first_event");

            Assert.That(
                SpinWait.SpinUntil(() => streamEnds ? listener.StoppedViewers.Length == 1 : listener.Count(ViewerId) == 2, TimeSpan.FromSeconds(5)),
                Is.True,
                "the activity should not wait for the next event");
        }

        /// <summary>
        /// A listener that throws when a session ends doesn't keep the other viewers and listeners from being told,
        /// or the session from being disposed.
        /// </summary>
        [Test]
        public void Listener_failing_when_the_session_ends_does_not_interrupt_the_cleanup()
        {
            const string otherViewerId = "other_profiler_uri";
            var session = new ManualSession("ended_session");
            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener { OnFirstStop = () => throw new InvalidOperationException("listener failed") };
            var secondListener = new CountingListener();
            monitor.AddSessionListener(listener);
            monitor.AddSessionListener(secondListener);
            monitor.StartMonitoringSession(ViewerId, session);
            monitor.StartMonitoringSession(otherViewerId, session);

            session.End();

            Assert.That(SpinWait.SpinUntil(() => session.IsDisposed, TimeSpan.FromSeconds(5)), Is.True, "the ended session should be disposed");
            Assert.That(listener.StoppedViewers, Is.EqualTo(new[] { ViewerId, otherViewerId }));
            Assert.That(secondListener.StoppedViewers, Is.EqualTo(new[] { ViewerId, otherViewerId }));
        }

        /// <summary>
        /// A listener can be added while another one is being told that the session ended, also from another thread.
        /// </summary>
        [Test]
        public void Listener_added_when_the_session_ends_does_not_interrupt_the_cleanup()
        {
            var session = new ManualSession("ended_session");
            var monitor = new ProfilerSessionMonitor();
            bool added = false;
            var secondListener = new CountingListener();
            monitor.AddSessionListener(new CountingListener
            {
                OnFirstStop = () => added = Task.Run(() => monitor.AddSessionListener(new CountingListener())).Wait(TimeSpan.FromSeconds(5))
            });
            monitor.AddSessionListener(secondListener);
            monitor.StartMonitoringSession(ViewerId, session);

            session.End();

            Assert.That(SpinWait.SpinUntil(() => session.IsDisposed, TimeSpan.FromSeconds(10)), Is.True, "the ended session should be disposed");
            Assert.That(added, Is.True, "adding a listener should not wait for the one being told");
            Assert.That(secondListener.StoppedViewers, Is.EqualTo(new[] { ViewerId }));
        }

        /// <summary>
        /// A stream can end before Start returns. The viewer that is being registered is still told.
        /// </summary>
        [Test]
        public void Session_ending_while_it_starts_tells_its_viewer()
        {
            var session = new ManualSession("ended_session");
            session.OnStart = () =>
            {
                session.End();
                // give the end time to be handled before the viewer is registered
                Thread.Sleep(200);
            };
            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener();
            monitor.AddSessionListener(listener);

            monitor.StartMonitoringSession(ViewerId, session);

            Assert.That(SpinWait.SpinUntil(() => session.IsDisposed, TimeSpan.FromSeconds(5)), Is.True, "the ended session should be disposed");
            Assert.That(listener.StoppedViewers, Is.EqualTo(new[] { ViewerId }));
        }

        /// <summary>
        /// A session whose start failed has no viewers. Its end still removes and disposes it.
        /// </summary>
        [Test]
        public void Session_that_failed_to_start_is_disposed_when_it_ends()
        {
            var session = new ManualSession("failed_session") { OnStart = () => throw new InvalidOperationException("start failed") };
            var monitor = new ProfilerSessionMonitor();
            monitor.AddSessionListener(new CountingListener());
            Assert.Throws<InvalidOperationException>(() => monitor.StartMonitoringSession(ViewerId, session));

            session.End();

            Assert.That(SpinWait.SpinUntil(() => session.IsDisposed, TimeSpan.FromSeconds(5)), Is.True, "the ended session should be disposed");
        }

        /// <summary>
        /// Nothing keeps processing a session after its end was handled.
        /// </summary>
        [Test]
        public void Ended_session_is_not_processed_again()
        {
            var session = new ManualSession("ended_session");
            var monitor = new ProfilerSessionMonitor();
            var listener = new CountingListener();
            monitor.AddSessionListener(listener);
            monitor.StartMonitoringSession(ViewerId, session);

            session.End();

            Assert.That(SpinWait.SpinUntil(() => listener.StoppedViewers.Length == 1, TimeSpan.FromSeconds(5)), Is.True);
            Thread.Sleep(200);
            int reads = session.IdReads;
            Assert.That(SpinWait.SpinUntil(() => session.IdReads != reads, TimeSpan.FromSeconds(1)), Is.False,
                "the monitor should not look at the ended session any more");
        }

        /// <summary>
        /// Starting a paused viewer resumes it, and stopping a viewer that moved stops the session it is on now.
        /// </summary>
        [Test]
        public void Starting_an_existing_viewer_stores_its_new_state()
        {
            var firstSession = new LiveStreamXEventSession(
                () => new TestLiveEventFetcher(Array.Empty<TestXEvent>(), keepStreamOpen: true), new SessionId("first_session"));
            var secondSession = new LiveStreamXEventSession(
                () => new TestLiveEventFetcher(Array.Empty<TestXEvent>(), keepStreamOpen: true), new SessionId("second_session"));
            var monitor = new ProfilerSessionMonitor();

            try
            {
                monitor.StartMonitoringSession(ViewerId, firstSession);
                Assert.That(monitor.PauseViewer(ViewerId, out bool isPaused), Is.True);
                Assert.That(isPaused, Is.True);

                monitor.StartMonitoringSession(ViewerId, secondSession);

                Assert.That(monitor.PauseViewer(ViewerId, out isPaused), Is.True);
                Assert.That(isPaused, Is.True, "the viewer should have been active again, so this pauses it");
                Assert.That(monitor.StopMonitoringSession(ViewerId, out ProfilerSession stopped), Is.True);
                Assert.That(stopped.XEventSession, Is.SameAs(secondSession));
            }
            finally
            {
                firstSession.Stop();
                secondSession.Stop();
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

        /// <summary>
        /// A session whose events and end are sent by the test, on the test's own thread.
        /// </summary>
        private sealed class ManualSession : IObservableXEventSession, IObservable<ProfilerEvent>
        {
            private readonly SessionId id;
            private IObserver<ProfilerEvent> observer;
            private int idReads;

            public ManualSession(string id)
            {
                this.id = new SessionId(id);
            }

            public int IdReads => Volatile.Read(ref idReads);

            public SessionId Id
            {
                get
                {
                    Interlocked.Increment(ref idReads);
                    return id;
                }
            }

            public IObservable<ProfilerEvent> ObservableSessionEvents => this;

            public void Send(string name) => observer.OnNext(new ProfilerEvent(name, "timestamp"));

            public void End() => observer.OnCompleted();

            public Action OnStart { get; set; }

            public bool IsDisposed { get; private set; }

            public void Start() => OnStart?.Invoke();

            public void Stop() { }

            public IDisposable Subscribe(IObserver<ProfilerEvent> newObserver)
            {
                observer = newObserver;
                return new Subscription(this);
            }

            private sealed class Subscription(ManualSession session) : IDisposable
            {
                public void Dispose() => session.IsDisposed = true;
            }
        }

        private sealed class CountingListener : IProfilerSessionListener
        {
            private readonly ConcurrentDictionary<string, ConcurrentQueue<ProfilerEvent>> events = new();
            private readonly ConcurrentQueue<string> stoppedViewers = new();

            public Action OnFirstStop { get; init; }

            /// <summary>
            /// Called for each event, after it was counted, with the viewer and the event's name
            /// </summary>
            public Action<string, string> OnEvent { get; init; }

            public string[] StoppedViewers => stoppedViewers.ToArray();

            public void EventsAvailable(string sessionId, List<ProfilerEvent> newEvents)
            {
                var queue = events.GetOrAdd(sessionId, _ => new ConcurrentQueue<ProfilerEvent>());
                foreach (var e in newEvents)
                {
                    queue.Enqueue(e);
                    OnEvent?.Invoke(sessionId, e.Name);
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
