using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Threading;
using Ivi.Visa;

namespace HP663xxCtrl.Tests
{
    // Stands in for a VISA session: records every command and invents the answers.
    class FakeInstrument
    {
        public readonly List<string> Log = new List<string>();
        public string Idn;
        public bool Dead;              // stops answering
        public bool AsciiFormat;       // state of FORMAT, *RST puts it back to ASCII
        public string FailOn;          // a command containing this times out, once
        public string RefuseOn;        // a command containing this puts an error in the queue
        public bool NoTemperatures;    // firmware without DIAG:TEMP
        public bool NoRoughVoltage;    // firmware without DIAG:VOLT:OSD
        public bool OneOutputSwitch;   // OUTP2 and INST:COUP refused, as by the older 66309
        public bool NoH2;              // OUTP:TYPE H2 refused, as by A.02.02
        public string CurrentRange = "1";
        public bool LimitedOnce;       // the current limit was reached for a moment
        public string CompMode = "HREMOTE";
        public readonly Queue<string> ErrorQueue = new Queue<string>();
        public bool Disposed;
        public bool OverlapSeen;       // two threads used the session
        public IMessageBasedSession Session;

        public int Questionable;       // condition register

        // What A.01.03 of the 66332A does not have, from its command table
        private static readonly string[] Not66332A = {
            "FORM", "INST:", "OUTP2", "OUTPUT2", "VOLT2", "CURR2", "SENS:PROT", "SENSE:PROT", "OUTP:COMP", "OUTPUT:COMP",
            "OUTP:TYPE", "OUTPUT:TYPE", "DVM", "DLOG", "HIST", "DIAG:VOLT"
        };
        private readonly bool is66332A;

        private string last = "";
        private int user;
        private int lastThread;

        public FakeInstrument(string idn)
        {
            Idn = idn;
            // From the firmware: A.02.02 has no such commands, A.02.03 needs option 521 for them
            NoH2 = idn.Contains(",66309") && idn.EndsWith("A.02.02");
            OneOutputSwitch = NoH2 || idn.Contains(",66309") && idn.EndsWith("A.02.03");
            is66332A = idn.Contains(",66332A,");
            AsciiFormat = true;
            object io = new Proxy(typeof(IMessageBasedFormattedIO), FormattedIO).GetTransparentProxy();
            object raw = new Proxy(typeof(IMessageBasedRawIO), RawIO).GetTransparentProxy();
            Session = (IMessageBasedSession)new Proxy(typeof(IMessageBasedSession), delegate (string name, object[] args)
            {
                if (name == "get_FormattedIO") return io;
                if (name == "get_RawIO") return raw;
                if (name == "ReadStatusByte") return (StatusByteFlags)(Dead ? 0 : 16);
                if (name == "Dispose") Disposed = true;
                return null;
            }).GetTransparentProxy();
        }

        private bool Refused(string cmd)
        {
            string upper = cmd.ToUpper();
            if (is66332A)
            {
                foreach (string missing in Not66332A) if (upper.Contains(missing)) return true;
            }
            return OneOutputSwitch && (upper.Contains("OUTP2") || upper.Contains("OUTPUT2") || upper.Contains("INST:COUP")) ||
                NoH2 && upper.EndsWith("TYPE H2");
        }

        public string[] Commands()
        {
            lock (Log) { return Log.ToArray(); }
        }

        public string DLogConfig = "CURR,3,ACDC,0.0050076,1024,IMM"; // of the last CONF:DLOG
        public bool RefuseDLogConfig;
        public bool SplitNewline; // the newline of a block comes in a read of its own
        public Queue<byte[]> DLogBlocks = new Queue<byte[]>(); // answers to FETC:ARR:DLOG?
        private byte[] block;
        public string HistogramConfig;
        public bool RefuseHistogramRead;
        public bool IntegerFormat;
        public uint[] HistogramCounts = { 1, 2, 70000, 0, 0, 0, 0, 0x80000001 };

        private byte[] HistogramBlock()
        {
            string length = (HistogramCounts.Length * 4).ToString();
            var bytes = new List<byte>(System.Text.Encoding.ASCII.GetBytes("#" + length.Length + length));
            foreach (uint count in HistogramCounts)
            {
                byte[] b = BitConverter.GetBytes(count);
                Array.Reverse(b);
                bytes.AddRange(b);
            }
            bytes.Add(10);
            return bytes.ToArray();
        }

        // The format of the 66319D: "#", the length, three times the number of points,
        // then mean, minimum and maximum of each, as big endian floats and a newline
        public static byte[] DLogBlock(params float[] means)
        {
            var values = new List<float> { means.Length, means.Length, means.Length };
            foreach (float mean in means) values.AddRange(new[] { mean, mean - 0.125f, mean + 0.25f });
            string length = (values.Count * 4).ToString();
            var bytes = new List<byte>(System.Text.Encoding.ASCII.GetBytes("#" + length.Length + length));
            foreach (float value in values)
            {
                byte[] b = BitConverter.GetBytes(value);
                Array.Reverse(b);
                bytes.AddRange(b);
            }
            bytes.Add(10);
            return bytes.ToArray();
        }

        private object RawIO(string name, object[] args)
        {
            if (name == "Read" && last.EndsWith("FETC:ARR:HIST?") && IntegerFormat && HistogramConfig != null && !RefuseHistogramRead)
            {
                byte[] all = HistogramBlock();
                if (block == null)
                {
                    block = all;
                    return new byte[] { all[0] };
                }
                block = null;
                var rest = new byte[all.Length - 1];
                Array.Copy(all, 1, rest, 0, rest.Length);
                return rest;
            }
            if (name == "Read" && last.StartsWith("FETC:ARR:DLOG?") && (block != null || DLogBlocks.Count > 0))
            {
                if (block == null)
                {
                    block = DLogBlocks.Dequeue();
                    return new byte[] { block[0] };
                }
                if (block.Length == 1)
                {
                    block = null;
                    return new byte[] { 10 };
                }
                var rest = new byte[block.Length - (SplitNewline ? 2 : 1)];
                Array.Copy(block, 1, rest, 0, rest.Length);
                block = SplitNewline ? new byte[] { 10 } : null;
                return rest;
            }
            throw new TimeoutException("no data log data");
        }

        private object FormattedIO(string name, object[] args)
        {
            int thread = Thread.CurrentThread.ManagedThreadId;
            if (lastThread != 0 && lastThread != thread) OverlapSeen = true;
            lastThread = thread;
            if (Interlocked.Exchange(ref user, 1) == 1) OverlapSeen = true;
            try
            {
                if (name == "WriteLine")
                {
                    last = (string)args[0];
                    lock (Log) { Log.Add(last); }
                    if (last.StartsWith("CONF:DLOG ") && !RefuseDLogConfig) DLogConfig = last.Substring(10);
                    if (last.StartsWith("CONF:HIST ")) HistogramConfig = last.Substring(10).Replace("MIN,MAX", "0,3.07125");
                    if (last.StartsWith("FORMAT ")) IntegerFormat = last.StartsWith("FORMAT INT");
                    if (last.StartsWith("ABORT")) block = null;
                    if (RefuseOn != null && last.Contains(RefuseOn)) ErrorQueue.Enqueue("-222,\"Data out of range\"");
                    if (Refused(last)) ErrorQueue.Enqueue("-113,\"Undefined header\"");
                    if (last.StartsWith("*CLS")) ErrorQueue.Clear();
                    if (last.StartsWith("*RST")) AsciiFormat = true;
                    if (last.StartsWith("FORMAT REAL")) AsciiFormat = false;
                    return null;
                }
                if (Dead) throw new TimeoutException("timeout");
                if (FailOn != null && last.Contains(FailOn))
                {
                    FailOn = null;
                    throw new TimeoutException("timeout");
                }
                if (Refused(last)) throw new TimeoutException("timeout");
                if (NoRoughVoltage && last.StartsWith("DIAG:VOLT")) throw new TimeoutException("timeout");
                if (NoTemperatures && last.StartsWith("DIAG:TEMP")) throw new TimeoutException("timeout");
                if (name == "ReadLineBinaryBlockOfSingle")
                {
                    if (AsciiFormat) throw new FormatException("not a binary block");
                    return new float[] { 1, 2, 3, 4 };
                }
                if (name == "ReadLineListOfSingle")
                {
                    if (!is66332A) throw new FormatException("not a list");
                    return new float[] { 1, 2, 9.91E37f, 4 };
                }
                if (name == "ReadLine") return Answer(last) + "\n";
                throw new NotSupportedException(name);
            }
            finally
            {
                user = 0;
            }
        }

        // Of the high current range
        private string FullScale { get { return is66332A ? "5.1188" : "3.07125"; } }

        private string Answer(string cmd)
        {
            string upper = cmd.ToUpper();
            if (upper.StartsWith("*IDN")) return Idn;
            if (upper.StartsWith("SYST") && upper.Contains("ERR"))
            {
                return ErrorQueue.Count > 0 ? ErrorQueue.Dequeue() : "+0,\"No error\"";
            }
            if (upper.StartsWith("CONF:HIST?")) return HistogramConfig;
            if (upper.StartsWith("CONF:DLOG?")) return DLogConfig;
            if (upper.Contains("DET") && upper.EndsWith("?")) return "ACDC";
            if (upper == "DIAG:TEMP:AMB?;TUNN?") return "2.65625E+01;3.4E+01";
            if (upper == "DIAG:VOLT:OSD?") return "4.96E+00";
            if (upper == "MEAS:CURR2?") return "0.5";
            if (upper == "SENS:CURR:RANG?") return CurrentRange;
            if (upper.StartsWith("STAT:OPER:COND?") && upper.EndsWith(":STAT:OPER?"))
            {
                string events = LimitedOnce ? "1280" : "256"; // CV, and CC+ in between
                LimitedOnce = false; // reading clears it
                return "256;" + Questionable + ";" + FullScale + (upper.Contains("OUTP2") ? ";1;1;0;1;" : ";1;1;0;") + events;
            }
            if (upper == "OUTP:TYPE?") return "HIGH";
            if (upper == "OUTP:COMP:MODE?") return CompMode;
            if (upper == ":SENSE:CURR:RANGE?") return FullScale;
            if (upper.Contains("TINT?")) return "1.56E-5";
            if (upper.StartsWith("DIAG:PEEK"))
            {
                string words = "";
                foreach (string part in cmd.Split(';'))
                {
                    uint address = Convert.ToUInt32(part.Substring(part.IndexOf("#H") + 2), 16);
                    words += (words == "" ? "" : ";") + "#H" + (0x62000000 + address).ToString("X8");
                }
                return words;
            }
            string answer = "";
            foreach (char c in cmd)
            {
                if (c == '?') answer += (answer == "" ? "" : ";") + "1";
            }
            return answer;
        }
    }

    // Implements a VISA interface without writing its hundred members.
    class Proxy : RealProxy
    {
        private readonly Func<string, object[], object> handler;

        public Proxy(Type type, Func<string, object[], object> handler) : base(type)
        {
            this.handler = handler;
        }

        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            object result;
            try
            {
                result = handler(call.MethodName, call.InArgs);
            }
            catch (Exception ex)
            {
                return new ReturnMessage(ex, call);
            }
            Type type = ((MethodInfo)call.MethodBase).ReturnType;
            if (result == null && type.IsValueType && type != typeof(void)) result = Activator.CreateInstance(type);
            return new ReturnMessage(result, null, 0, call.LogicalCallContext, call);
        }
    }
}
