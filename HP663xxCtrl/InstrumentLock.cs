using System;
using System.Threading;
using Ivi.Visa;

namespace HP663xxCtrl
{
    // Only one program may talk to an instrument: the answers of two would mix. The
    // window keeps this while it is connected, psu.exe for one command. Must be released
    // by the thread that took it.
    class InstrumentLock : IDisposable
    {
        private Mutex mutex;

        public InstrumentLock(string address, int timeout_ms)
        {
            var wanted = new Mutex(false, "Local\\HP663xxCtrl " + Name(address));
            bool taken;
            try
            {
                taken = wanted.WaitOne(timeout_ms);
            }
            catch (AbandonedMutexException)
            {
                taken = true; // the other program ended without releasing it
            }
            if (!taken)
            {
                wanted.Dispose();
                throw new InvalidOperationException(address + " is in use by another program (the HP663xxCtrl window or psu.exe). Disconnect it there first.");
            }
            mutex = wanted;
        }

        // The same for "GPIB0::5" and "GPIB0::5::INSTR"
        private static string Name(string address)
        {
            string name = address;
            try
            {
                ParseResult parsed;
                if (GlobalResourceManager.TryParse(address, out parsed) && !string.IsNullOrEmpty(parsed.ExpandedUnaliasedName))
                {
                    name = parsed.ExpandedUnaliasedName;
                }
            }
            catch (Exception)
            {
                // no VISA here, or not an address
            }
            return name.Trim().ToUpperInvariant().Replace('\\', '/');
        }

        public void Dispose()
        {
            if (mutex != null)
            {
                mutex.ReleaseMutex();
                mutex.Dispose();
                mutex = null;
            }
        }
    }
}
