using System;
using System.Collections.Generic;

namespace MSSQLTool.Completion
{
    /// <summary>
    /// Holds the most recent completion debug snapshot and notifies the debug panel.
    /// <para>
    /// Reports are only built while the panel is subscribed — the publish points sit on the
    /// per-keystroke path, so an unopened panel must cost nothing beyond one integer read.
    /// </para>
    /// </summary>
    internal static class CompletionDebugStore
    {
        private static readonly object Gate = new object();
        private static readonly List<Action<CompletionDebugReport>> Subscribers = new List<Action<CompletionDebugReport>>();
        private static CompletionDebugReport latest;
        private static bool follow = true;

        /// <summary>True while the debug panel is open; the completion pipeline skips work otherwise.</summary>
        internal static bool HasSubscribers
        {
            get { lock (Gate) return Subscribers.Count > 0; }
        }

        /// <summary>When false, automatic snapshots are ignored and the panel keeps what it shows.</summary>
        internal static bool Follow
        {
            get { lock (Gate) return follow; }
            set
            {
                lock (Gate) follow = value;
            }
        }

        internal static CompletionDebugReport Latest
        {
            get
            {
                lock (Gate) return latest;
            }
        }

        internal static void Subscribe(Action<CompletionDebugReport> handler)
        {
            if (handler == null) return;
            lock (Gate)
            {
                if (!Subscribers.Contains(handler)) Subscribers.Add(handler);
            }
        }

        internal static void Unsubscribe(Action<CompletionDebugReport> handler)
        {
            if (handler == null) return;
            lock (Gate) Subscribers.Remove(handler);
        }

        /// <summary>
        /// Publishes a snapshot.  <paramref name="force"/> bypasses the follow switch for snapshots
        /// the user asked for (opening the panel, pressing refresh).
        /// </summary>
        internal static void Publish(CompletionDebugReport report, bool force = false)
        {
            if (report == null) return;
            Action<CompletionDebugReport>[] listeners;
            lock (Gate)
            {
                if (Subscribers.Count == 0) return;
                if (!force && !follow) return;
                latest = report;
                listeners = Subscribers.ToArray();
            }

            foreach (Action<CompletionDebugReport> listener in listeners)
            {
                try { listener(report); }
                catch (Exception) { }
            }
        }

        internal static void Clear()
        {
            lock (Gate) latest = null;
        }
    }
}