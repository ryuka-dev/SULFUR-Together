using System;

namespace SULFURTogether
{
    /// <summary>
    /// LOG-1: a type lookup by full name that stays silent when the name does not exist. HarmonyX's
    /// <c>AccessTools.TypeByName</c> logs a warning for every name it cannot resolve, so the helpers that try several
    /// candidate namespaces in turn printed a warning for each wrong guess on every start. Use this in those candidate
    /// loops; a lookup that is expected to succeed should keep <c>AccessTools.TypeByName</c> (or <c>typeof</c>), so a
    /// real miss still shows up.
    /// </summary>
    internal static class GameTypeLookup
    {
        public static Type? Find(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            try
            {
                var t = Type.GetType(fullName, false);
                if (t != null) return t;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try
                    {
                        t = asm.GetType(fullName, false);
                        if (t != null) return t;
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }
    }
}
