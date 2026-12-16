using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Microsoft.Diagnostics.Tracing
{
    public enum TraceEventLevel { Verbose }

    public sealed record TraceEvent(Guid ProviderGuid, int ID, int Version, int EventDataLength, IntPtr DataStart, long TimeStampQPC);
}

namespace Microsoft.Diagnostics.Tracing.Session
{
    public sealed class TraceEventSession(string name) : IDisposable
    {
        public static readonly Channel<TraceEventSession> Readers = Channel.CreateUnbounded<TraceEventSession>();
        private readonly ManualResetEventSlim _stopped = new();
        private Guid _provider;
        public int BufferSizeMB { get; init; }
        public TraceEventSession Source => this;
        public event Action<TraceEvent>? AllEvents;
        public bool PauseDisposal { get; set; }
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseDisposal { get; } = new();

        public void EnableProvider(Guid provider, TraceEventLevel level, ulong keywords) => _provider = provider;

        public void Process()
        {
            Readers.Writer.TryWrite(this);
            if (!_stopped.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(name);
        }

        public bool Stop(bool noThrow)
        {
            _stopped.Set();
            return true;
        }

        public void Dispose()
        {
            Disposing.SetResult();
            if (PauseDisposal && !ReleaseDisposal.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException(name);
        }

        public void EmitTraffic(int pid)
        {
            IntPtr payload = Marshal.AllocHGlobal(20);
            try
            {
                Marshal.WriteInt32(payload, pid);
                Marshal.WriteInt32(payload, 4, 64 * 1024);
                Marshal.WriteInt16(payload, 16, 202);
                Marshal.WriteInt16(payload, 18, 101);
                long now = Stopwatch.GetTimestamp() / Stopwatch.Frequency;
                for (int age = 3; age >= 1; age--)
                    AllEvents?.Invoke(new TraceEvent(_provider, 42, 0, 20, payload, (now - age) * Stopwatch.Frequency));
            }
            finally { Marshal.FreeHGlobal(payload); }
        }

        public void EmitPaired(int pid, bool ipv6, long now, bool samePort)
        {
            int offset = ipv6 ? 40 : 16;
            IntPtr payload = Marshal.AllocHGlobal(offset + 4);
            try
            {
                Marshal.WriteInt32(payload, pid);
                for (int age = 2; age >= 1; age--)
                foreach (bool receive in new[] { false, true })
                {
                    Marshal.WriteInt32(payload, 4, receive ? 200 : 1200);
                    Marshal.WriteInt16(payload, offset, (short)(receive ? 101 : 202));
                    Marshal.WriteInt16(payload, offset + 2, (short)(receive ? (samePort ? 202 : 303) : 101));
                    for (int i = 0; i < (receive ? 6 : 24); i++)
                        AllEvents?.Invoke(new TraceEvent(_provider, (ipv6 ? 58 : 42) + (receive ? 1 : 0),
                            0, offset + 4, payload, (now - age) * Stopwatch.Frequency));
                }
            }
            finally { Marshal.FreeHGlobal(payload); }
        }
    }
}

namespace Serilog
{
    public static class Log
    {
        public static void Warning(string message) => Console.Error.WriteLine(message);
        public static void Warning(Exception error, string message) => Console.Error.WriteLine($"{message} ({error.Message})");
    }
}
