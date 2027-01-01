using System;

namespace HP663xxCtrl.CommandLine
{
    static class Program
    {
        static int Main(string[] args)
        {
            var psu = new PsuCommand(Console.Out, AppDomain.CurrentDomain.BaseDirectory);
            Console.CancelKeyPress += (s, e) =>
            {
                // Ends a running log in the normal way, so that the instrument is released
                e.Cancel = psu.Stop();
            };
            return psu.Run(args, Console.In);
        }
    }
}
