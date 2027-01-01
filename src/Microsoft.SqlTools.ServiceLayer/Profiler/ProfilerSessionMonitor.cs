//
// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
//

#nullable disable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.SqlTools.ServiceLayer.Profiler.Contracts;
using Microsoft.SqlTools.Utility;

namespace Microsoft.SqlTools.ServiceLayer.Profiler
{
    /// <summary>
    /// Class to monitor active profiler sessions using push-based event delivery
    /// </summary>
    public class ProfilerSessionMonitor : IProfilerSessionMonitor
    {
        private Lock sessionsLock = new();

        // Listeners are called under this lock, one call at a time. Take it before sessionsLock.
        private Lock listenersLock = new();

        private struct Viewer
        {
            public string Id { get; set; }
            public bool active { get; set; }

            public SessionId xeSessionId { get; set; }

            public Viewer(string Id, bool active, SessionId xeId)
            {
                this.Id = Id;
                this.active = active;
                this.xeSessionId = xeId;
            }
        };

        // XEvent Session Id's matched to the Profiler Id's watching them. Replace a list, never change it: a listener
        // may start or move a viewer while the list is being read
        private readonly Dictionary<SessionId, List<string>> sessionViewers = new Dictionary<SessionId, List<string>>();

        // XEvent Session Id's matched to their Profiler Sessions
        private readonly Dictionary<SessionId, ProfilerSession> monitoredSessions = new Dictionary<SessionId, ProfilerSession>();

        // ViewerId -> Viewer objects
        private readonly Dictionary<string, Viewer> allViewers = new Dictionary<string, Viewer>();

        // Replaced without a lock, never changed: a listener can be added while the others are being called
        private ImmutableList<IProfilerSessionListener> listeners = ImmutableList<IProfilerSessionListener>.Empty;

        /// <summary>
        /// Registers a session event Listener to receive a callback when events arrive
        /// </summary>
        public void AddSessionListener(IProfilerSessionListener listener)
        {
            ImmutableInterlocked.Update(ref this.listeners, current => current.Add(listener));
        }

        /// <summary>
        /// Start monitoring the provided session
        /// </summary>
        public bool StartMonitoringSession(string viewerId, IXEventSession session)
        {
            lock (this.sessionsLock)
            {
                // create new event session wrapper if needed
                if (!this.monitoredSessions.ContainsKey(session.Id))
                {
                    // Create ProfilerSession wrapper with callback to process events when they arrive
                    var profilerSession = new ProfilerSession(session, OnSessionActivity);

                    this.monitoredSessions.Add(session.Id, profilerSession);

                    // Start observable sessions to begin event streaming
                    if (session is IObservableXEventSession)
                    {
                        session.Start();
                    }
                }

                // create a new viewer, or configure existing viewer
                Viewer viewer;
                if (!this.allViewers.TryGetValue(viewerId, out viewer))
                {
                    viewer = new Viewer(viewerId, true, session.Id);
                }
                else
                {
                    // A viewer watches one XEvent session at a time, and is listed there once: creating a session and then
                    // starting it both register the same viewer, and a second entry would send it every event twice
                    if (this.sessionViewers.TryGetValue(viewer.xeSessionId, out List<string> previousViewers))
                    {
                        this.sessionViewers[viewer.xeSessionId] = previousViewers.Where(id => id != viewerId).ToList();
                    }
                    viewer.active = true;
                    viewer.xeSessionId = session.Id;
                }
                // Viewer is a struct, so store the updated copy
                allViewers[viewerId] = viewer;

                // add viewer to XEvent session viewers
                this.sessionViewers[session.Id] = new List<string>(this.sessionViewers.GetValueOrDefault(session.Id, new List<string>())) { viewerId };
            }

            return true;
        }

        /// <summary>
        /// Callback invoked when a session has activity (events, completion, or error)
        /// </summary>
        private void OnSessionActivity(ProfilerSession session)
        {
            ProcessSession(session);
        }

        /// <summary>
        /// Stop monitoring the session watched by viewerId
        /// </summary>
        public bool StopMonitoringSession(string viewerId, out ProfilerSession session)
        {
            lock (this.sessionsLock)
            {
                Viewer v;
                if (this.allViewers.TryGetValue(viewerId, out v))
                {
                    return RemoveSession(v.xeSessionId, out session);
                }
                else
                {
                    session = null;
                    return false;
                }
            }
        }

        /// <summary>
        /// Toggle the pause state for the viewer
        /// </summary>
        /// <param name="viewerId">The viewer identifier</param>
        /// <param name="isPaused">When successful, contains the new pause state (true = paused, false = active)</param>
        /// <returns>True if the viewer was found and toggled, false otherwise</returns>
        public bool PauseViewer(string viewerId, out bool isPaused)
        {
            isPaused = false;

            if (string.IsNullOrEmpty(viewerId))
            {
                return false;
            }

            lock (this.sessionsLock)
            {
                if (this.allViewers.TryGetValue(viewerId, out Viewer v))
                {
                    v.active = !v.active;
                    this.allViewers[viewerId] = v;
                    isPaused = !v.active; // active=false means paused=true
                    return true;
                }
                return false;
            }
        }

        private bool RemoveSession(SessionId sessionId, out ProfilerSession session)
        {
            lock (this.sessionsLock)
            {
                if (this.monitoredSessions.Remove(sessionId, out session))
                {
                    //remove all viewers for this session
                    List<string> viewerIds;
                    if (sessionViewers.Remove(sessionId, out viewerIds))
                    {
                        foreach (String viewerId in viewerIds)
                        {
                            this.allViewers.Remove(viewerId);
                        }
                        return true;
                    }
                    else
                    {
                        session = null;
                        return false;
                    }
                }
                else
                {
                    session = null;
                    return false;
                }
            }
        }

        /// <summary>
        /// Whether this session is the one monitored under its id. A session that was removed can still report
        /// events or its end after a new session started with the same id. Call it under sessionsLock.
        /// </summary>
        private bool IsMonitored(ProfilerSession session)
        {
            return this.monitoredSessions.TryGetValue(session.XEventSession.Id, out var monitored)
                && ReferenceEquals(monitored, session);
        }

        /// <summary>
        /// Whether this viewer is active and watches this session. Call it under sessionsLock.
        /// </summary>
        private bool IsWatching(string viewerId, ProfilerSession session)
        {
            return IsMonitored(session)
                && this.allViewers.TryGetValue(viewerId, out var viewer)
                && viewer.active
                && viewer.xeSessionId.Equals(session.XEventSession.Id);
        }

        /// <summary>
        /// Process a session for new XEvents (push-based delivery)
        /// </summary>
        private void ProcessSession(ProfilerSession session)
        {
            if (session.TryEnterProcessing())
            {
                Task.Run(() =>
                {
                    bool ended = false;
                    try
                    {
                        int totalEventsSent = 0;
                        int emptyReadsInARow = 0;

                        // Keep processing until the session is complete and all events are drained.
                        // We use a counter to handle the race condition where events might still be
                        // arriving while we're checking for completion.
                        while (true)
                        {
                            var events = session.GetCurrentEvents().ToList();

                            if (events.Count > 0)
                            {
                                totalEventsSent += events.Count;
                                emptyReadsInARow = 0;

                                // notify all active viewers for the session
                                lock (this.listenersLock)
                                lock (this.sessionsLock)
                                {
                                    if (this.sessionViewers.TryGetValue(session.XEventSession.Id, out var viewerIds))
                                    {
                                        // Checked right before each call: the previous one may have moved this viewer or stopped the session
                                        foreach (string viewerId in viewerIds.Where(id => IsWatching(id, session)))
                                        {
                                            SendEventsToListeners(viewerId, events);
                                        }
                                    }
                                }
                            }
                            else
                            {
                                emptyReadsInARow++;

                                if (session.Completed)
                                {
                                    // Race condition guard: When session.Completed becomes true (set by XELite
                                    // stream completion), there may still be events in the buffer that were
                                    // added between our last read and the completion signal. We require two
                                    // consecutive empty reads after completion to ensure all buffered events
                                    // have been drained before cleanup.
                                    //
                                    // This is NOT an XELite API contract - it's a defensive pattern to handle
                                    // the timing gap between event buffering and completion notification.
                                    if (emptyReadsInARow >= 2)
                                    {
                                        // Two consecutive empty reads after completion - buffer is fully drained
                                        ended = true;
                                        RemoveEndedSession(session);
                                        return;
                                    }
                                    // First empty read after completion - loop once more to catch any late events
                                }
                                else
                                {
                                    // No events and not completed - exit and wait for callback
                                    break;
                                }
                            }
                        }
                    }
                    finally
                    {
                        session.ExitProcessing();

                        // An event, or the end of the stream, that arrived after the last read found this pass
                        // still running, so its callback could not start another one. Start it here, also when a
                        // listener threw, or that event waits until the next one arrives.
                        if (!ended && (session.HasPendingEvents || session.Completed))
                        {
                            ProcessSession(session);
                        }
                    }
                });
            }
        }

        /// <summary>
        /// Remove a session whose stream ended, then tell its viewers. Listeners are called without sessionsLock,
        /// so they can start or stop sessions, or wait for a thread that does.
        /// </summary>
        private void RemoveEndedSession(ProfilerSession session)
        {
            SessionId sessionId = session.XEventSession.Id;

            // Held until the viewers are told, so that a new session's events come after the old session's end
            lock (this.listenersLock)
            {
                List<string> viewerIds;
                lock (this.sessionsLock)
                {
                    if (!IsMonitored(session))
                    {
                        return;
                    }
                    viewerIds = this.sessionViewers.GetValueOrDefault(sessionId, new List<string>());
                    RemoveSession(sessionId, out _);
                }
                SendStoppedSessionInfoToListeners(viewerIds, sessionId, session.Error?.Message);
            }
            session.Dispose();
        }

        /// <summary>
        /// Notify listeners about closed sessions. Call it under listenersLock.
        /// </summary>
        private void SendStoppedSessionInfoToListeners(List<string> viewerIds, SessionId sessionId, string errorMessage)
        {
            foreach (var listener in this.listeners)
            {
                foreach (string viewerId in viewerIds)
                {
                    try
                    {
                        listener.SessionStopped(viewerId, sessionId, errorMessage);
                    }
                    catch (Exception ex)
                    {
                        // The session is already removed, so nobody else would be told later
                        Logger.Error(ex);
                    }
                }
            }
        }

        /// <summary>
        /// Notify listeners when new profiler events are available. Call it under listenersLock.
        /// </summary>
        private void SendEventsToListeners(string sessionId, List<ProfilerEvent> events)
        {
            foreach (var listener in this.listeners)
            {
                listener.EventsAvailable(sessionId, events);
            }
        }

    }
}
