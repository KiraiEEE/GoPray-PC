using System;
using System.Runtime;
using System.Runtime.InteropServices;

namespace GoPray.Services
{
    /// <summary>
    /// Hands memory back to Windows at the few moments GoPray goes idle (start-up settled, the
    /// full window released). The real savings come from not loading things in the first place;
    /// this just stops a one-off spike from sitting in Task Manager all day.
    /// </summary>
    public static class Memory
    {
        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr min, IntPtr max);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        public static void Trim()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch (Exception ex) { App.LogError(ex); }
        }
    }
}
