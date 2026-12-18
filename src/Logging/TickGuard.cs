using System;
using System.Collections.Generic;
using UnityEngine;

namespace SULFURTogether.Logging
{
    /// <summary>
    /// GU111-2: runs one per-frame tick so that its failure stays its own, and reports that failure without
    /// flooding the log.
    /// <para>A tick that throws used to take every tick after it in the same frame down with it: a method that
    /// references a game member a new build removed or re-signed fails to JIT at the call, before its own try/catch
    /// can run, so the exception lands in the caller. On game 1.1.1 one such call stopped the whole boss tick on every
    /// frame and wrote a warning each time (thousands per run). Each guarded tick now fails alone.</para>
    /// <para>The tick is always run again on the next frame: a JIT failure in a helper the tick reaches only on some
    /// paths must not switch off the paths that still work. Reporting is rate-limited per tick: the first failure
    /// is logged at once, the same failure again at most once a minute with how often it recurred, a different one
    /// at once. A missing game member or type is an Error (the mod cannot run that code on this game build); any
    /// other exception is a Warning with its stack. Logging never changes whether or how a tick runs.</para>
    /// </summary>
    internal static class TickGuard
    {
        private const float RepeatReportSeconds = 60f;

        private sealed class Failure
        {
            public string Signature = "";
            public float NextReportAt;
            public int Unreported;
        }

        private static readonly Dictionary<string, Failure> _failures = new Dictionary<string, Failure>();

        /// <summary>Run <paramref name="tick"/>; an exception is reported under <paramref name="name"/> and not rethrown.
        /// Pass a static method group: the compiler caches its delegate, so this allocates nothing per frame.</summary>
        public static void Run(string name, Action tick)
        {
            try { tick(); }
            catch (Exception ex) { Report(name, ex); }
        }

        /// <summary>Report a failure of the per-frame tick <paramref name="name"/>, rate-limited as described above.
        /// For a tick that catches its own exceptions. Never throws.</summary>
        public static void Report(string name, Exception ex)
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                string signature = ex.GetType().Name + ": " + ex.Message;
                if (!_failures.TryGetValue(name, out var failure))
                {
                    failure = new Failure();
                    _failures[name] = failure;
                }
                else if (failure.Signature == signature && now < failure.NextReportAt)
                {
                    failure.Unreported++;
                    return;
                }

                string again = failure.Signature == signature && failure.Unreported > 0
                    ? $" (again; {failure.Unreported} more time(s) since the last report)"
                    : "";
                failure.Signature = signature;
                failure.NextReportAt = now + RepeatReportSeconds;
                failure.Unreported = 0;

                if (IsBindingFailure(ex))
                    Plugin.Log.Error($"[Tick] {name} cannot run on this game build{again}: {signature}");
                else
                    Plugin.Log.Warn($"[Tick] {name} failed{again}: {ex}");
            }
            catch { /* reporting must never break the frame */ }
        }

        // MissingMethodException and MissingFieldException derive from MissingMemberException.
        private static bool IsBindingFailure(Exception ex) => ex is MissingMemberException || ex is TypeLoadException;
    }
}
