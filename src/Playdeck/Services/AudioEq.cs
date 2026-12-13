using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Playdeck.Services
{
    // Real equalizer levels from actual audio. When Spotify is the
    // media source this captures only the Spotify process tree with
    // WASAPI process loopback. Otherwise, or if that fails, it
    // falls back to loopback of the default output device. If both
    // fail the bars stay flat. Nothing is recorded, stored or sent
    // anywhere, samples live in one small ring buffer.
    public class AudioEq
    {
        public event Action<float[]> Levels;
        public string Mode { get; private set; } = "off";

        private Thread _thread;
        private volatile bool _running;
        private int _pid;
        private string _source = "";
        private DateTime _retryAt = DateTime.MinValue;
        private readonly float[] _smoothed = new float[6];

        public void Ensure(string sourceAppId)
        {
            bool spotify = (sourceAppId ?? "").IndexOf(
                "spotify", StringComparison.OrdinalIgnoreCase) >= 0;
            int pid = spotify ? FindSpotifyPid() : 0;
            if (_running && pid == _pid && sourceAppId == _source) return;
            if (_running) Stop();
            if (DateTime.UtcNow < _retryAt) return;
            _pid = pid;
            _source = sourceAppId ?? "";
            _running = true;
            _thread = new Thread(() => CaptureLoop(pid))
            {
                IsBackground = true,
                Name = "Playdeck EQ",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            Mode = "off";
            Array.Clear(_smoothed, 0, _smoothed.Length);
            Levels?.Invoke(new float[6]);
        }

        private static int FindSpotifyPid()
        {
            try
            {
                var procs = Process.GetProcessesByName("Spotify");
                if (procs.Length == 0) return 0;
                var main = procs.FirstOrDefault(
                    p => p.MainWindowHandle != IntPtr.Zero);
                return (main ?? procs[0]).Id;
            }
            catch { return 0; }
        }

        private void CaptureLoop(int pid)
        {
            IntPtr client = IntPtr.Zero;
            IntPtr capture = IntPtr.Zero;
            IntPtr formatPtr = IntPtr.Zero;
            var format = new WaveFormat
            {
                Tag = 3, Channels = 2, SampleRate = 48000,
                AvgBytesPerSec = 48000 * 8, BlockAlign = 8, Bits = 32,
            };
            try
            {
                if (pid > 0)
                {
                    client = ActivateProcessLoopback(pid);
                    if (client != IntPtr.Zero) Mode = "spotify";
                }
                if (client == IntPtr.Zero)
                {
                    client = ActivateDefaultLoopback(out formatPtr,
                        out format);
                    if (client != IntPtr.Zero) Mode = "system";
                }
                if (client == IntPtr.Zero)
                {
                    _retryAt = DateTime.UtcNow.AddSeconds(15);
                    return;
                }

                // AUDCLNT_STREAMFLAGS_LOOPBACK | EVENTCALLBACK
                const uint flags = 0x00020000 | 0x00040000;
                IntPtr fmt = formatPtr;
                if (fmt == IntPtr.Zero)
                {
                    fmt = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormat>());
                    Marshal.StructureToPtr(format, fmt, false);
                    formatPtr = fmt;
                }
                int hr = CallInitialize(client, 0, flags, 200000, 0,
                    fmt, IntPtr.Zero);
                if (hr < 0)
                {
                    _retryAt = DateTime.UtcNow.AddSeconds(15);
                    return;
                }
                using var ready = new ManualResetEvent(false);
                CallSetEventHandle(client, ready.SafeWaitHandle
                    .DangerousGetHandle());
                var captureIid = new Guid(
                    "C8ADBD64-E71E-48A0-A4DE-185C395CD317");
                if (CallGetService(client, ref captureIid, out capture) < 0
                    || capture == IntPtr.Zero)
                {
                    _retryAt = DateTime.UtcNow.AddSeconds(15);
                    return;
                }
                if (CallStart(client) < 0)
                {
                    _retryAt = DateTime.UtcNow.AddSeconds(15);
                    return;
                }

                const int fftSize = 2048;
                var ring = new float[fftSize];
                int ringPos = 0;
                long samplesSinceFft = 0;
                int bytesPerFrame = Math.Max(1, (int)format.BlockAlign);
                int channels = Math.Max(1, (int)format.Channels);
                while (_running)
                {
                    ready.WaitOne(100);
                    while (_running)
                    {
                        uint frames;
                        if (CallGetNextPacket(capture, out frames) < 0
                            || frames == 0)
                            break;
                        IntPtr data;
                        uint got;
                        uint bufferFlags;
                        if (CallGetBuffer(capture, out data, out got,
                                out bufferFlags) < 0)
                            break;
                        bool silent = (bufferFlags & 2) != 0;
                        for (uint i = 0; i < got; i++)
                        {
                            float sample = 0;
                            if (!silent && data != IntPtr.Zero)
                            {
                                for (int ch = 0; ch < channels; ch++)
                                    sample += ReadSample(data,
                                        (int)(i * bytesPerFrame)
                                        + ch * (format.Bits / 8), format);
                                sample /= channels;
                            }
                            ring[ringPos] = sample;
                            ringPos = (ringPos + 1) % fftSize;
                            samplesSinceFft++;
                        }
                        CallReleaseBuffer(capture, got);
                    }
                    if (samplesSinceFft >= format.SampleRate / 30)
                    {
                        samplesSinceFft = 0;
                        EmitBands(ring, ringPos, (int)format.SampleRate);
                    }
                }
                CallStop(client);
            }
            catch
            {
                _retryAt = DateTime.UtcNow.AddSeconds(15);
            }
            finally
            {
                _running = false;
                Mode = "off";
                if (capture != IntPtr.Zero) Marshal.Release(capture);
                if (client != IntPtr.Zero) Marshal.Release(client);
                if (formatPtr != IntPtr.Zero) Marshal.FreeHGlobal(formatPtr);
            }
        }

        private static float ReadSample(IntPtr data, int offset,
            WaveFormat format)
        {
            try
            {
                if (format.Tag == 3 && format.Bits == 32)
                    return BitConverter.Int32BitsToSingle(
                        Marshal.ReadInt32(data, offset));
                if (format.Bits == 16)
                    return Marshal.ReadInt16(data, offset) / 32768f;
                if (format.Bits == 32)
                    return Marshal.ReadInt32(data, offset) / 2147483648f;
                if (format.Bits == 24)
                {
                    int v = Marshal.ReadByte(data, offset)
                        | Marshal.ReadByte(data, offset + 1) << 8
                        | Marshal.ReadByte(data, offset + 2) << 16;
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    return v / 8388608f;
                }
            }
            catch { }
            return 0;
        }

        private void EmitBands(float[] ring, int ringPos, int sampleRate)
        {
            const int n = 2048;
            var re = new double[n];
            var im = new double[n];
            for (int i = 0; i < n; i++)
            {
                double window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (n - 1));
                re[i] = ring[(ringPos + i) % n] * window;
            }
            Fft(re, im);
            double[] edges = { 40, 120, 300, 800, 2000, 5000, 14000 };
            var levels = new float[6];
            for (int band = 0; band < 6; band++)
            {
                int lo = Math.Max(1,
                    (int)(edges[band] * n / sampleRate));
                int hi = Math.Min(n / 2,
                    Math.Max(lo + 1, (int)(edges[band + 1] * n / sampleRate)));
                double peak = 0;
                for (int i = lo; i < hi; i++)
                {
                    double mag = Math.Sqrt(re[i] * re[i] + im[i] * im[i])
                        / (n / 4.0);
                    if (mag > peak) peak = mag;
                }
                double db = 20 * Math.Log10(peak + 1e-9);
                double level = Math.Clamp((db + 72) / 58, 0, 1);
                float prev = _smoothed[band];
                float next = level > prev
                    ? (float)level
                    : prev * 0.82f + (float)level * 0.18f;
                _smoothed[band] = next;
                levels[band] = next;
            }
            Levels?.Invoke(levels);
        }

        private static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    (re[i], re[j]) = (re[j], re[i]);
                    (im[i], im[j]) = (im[j], im[i]);
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double ang = -2 * Math.PI / len;
                double wr = Math.Cos(ang), wi = Math.Sin(ang);
                for (int i = 0; i < n; i += len)
                {
                    double cwr = 1, cwi = 0;
                    for (int j = 0; j < len / 2; j++)
                    {
                        int a = i + j, b = i + j + len / 2;
                        double vr = re[b] * cwr - im[b] * cwi;
                        double vi = re[b] * cwi + im[b] * cwr;
                        re[b] = re[a] - vr;
                        im[b] = im[a] - vi;
                        re[a] += vr;
                        im[a] += vi;
                        double next = cwr * wr - cwi * wi;
                        cwi = cwr * wi + cwi * wr;
                        cwr = next;
                    }
                }
            }
        }

        // ---- WASAPI activation ----

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveFormat
        {
            public ushort Tag;
            public ushort Channels;
            public uint SampleRate;
            public uint AvgBytesPerSec;
            public ushort BlockAlign;
            public ushort Bits;
            public ushort ExtraSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ActivationParams
        {
            public uint ActivationType;
            public uint TargetProcessId;
            public uint ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort Vt;
            [FieldOffset(8)] public uint BlobSize;
            [FieldOffset(16)] public IntPtr BlobData;
        }

        [ComImport]
        [Guid("41D949AB-9862-444A-80F6-C261334DA5A8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivationHandler
        {
            void ActivateCompleted(IntPtr operation);
        }

        [ComImport]
        [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAgileObject { }

        private class ActivationHandler : IActivationHandler, IAgileObject
        {
            public readonly ManualResetEvent Done =
                new ManualResetEvent(false);
            public IntPtr Operation;

            public void ActivateCompleted(IntPtr operation)
            {
                Operation = operation;
                if (operation != IntPtr.Zero) Marshal.AddRef(operation);
                Done.Set();
            }
        }

        [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode)]
        private static extern int ActivateAudioInterfaceAsync(
            string devicePath, ref Guid riid, IntPtr activationParams,
            [MarshalAs(UnmanagedType.Interface)] IActivationHandler handler,
            out IntPtr operation);

        private static IntPtr ActivateProcessLoopback(int pid)
        {
            IntPtr paramsPtr = IntPtr.Zero;
            IntPtr variantPtr = IntPtr.Zero;
            IntPtr operation = IntPtr.Zero;
            var handler = new ActivationHandler();
            try
            {
                var activation = new ActivationParams
                {
                    ActivationType = 1,
                    TargetProcessId = (uint)pid,
                    ProcessLoopbackMode = 0,
                };
                paramsPtr = Marshal.AllocHGlobal(
                    Marshal.SizeOf<ActivationParams>());
                Marshal.StructureToPtr(activation, paramsPtr, false);
                var variant = new PropVariant
                {
                    Vt = 65, // VT_BLOB
                    BlobSize = (uint)Marshal.SizeOf<ActivationParams>(),
                    BlobData = paramsPtr,
                };
                variantPtr = Marshal.AllocHGlobal(24);
                Marshal.StructureToPtr(variant, variantPtr, false);
                var iid = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
                int hr = ActivateAudioInterfaceAsync(
                    "VAD\\Process_Loopback", ref iid, variantPtr,
                    handler, out operation);
                if (hr < 0) return IntPtr.Zero;
                if (!handler.Done.WaitOne(3000)) return IntPtr.Zero;
                IntPtr op = handler.Operation != IntPtr.Zero
                    ? handler.Operation : operation;
                if (op == IntPtr.Zero) return IntPtr.Zero;
                int activateHr;
                IntPtr client;
                var getResult = Vtable<GetActivateResultDelegate>(op, 3);
                hr = getResult(op, out activateHr, out client);
                if (hr < 0 || activateHr < 0) return IntPtr.Zero;
                return client;
            }
            catch { return IntPtr.Zero; }
            finally
            {
                if (handler.Operation != IntPtr.Zero)
                    Marshal.Release(handler.Operation);
                if (operation != IntPtr.Zero
                    && operation != handler.Operation)
                    Marshal.Release(operation);
                if (variantPtr != IntPtr.Zero) Marshal.FreeHGlobal(variantPtr);
                if (paramsPtr != IntPtr.Zero) Marshal.FreeHGlobal(paramsPtr);
            }
        }

        [DllImport("ole32.dll")]
        private static extern int CoCreateInstance(ref Guid clsid,
            IntPtr outer, uint context, ref Guid iid, out IntPtr obj);

        private static IntPtr ActivateDefaultLoopback(
            out IntPtr formatPtr, out WaveFormat format)
        {
            formatPtr = IntPtr.Zero;
            format = default;
            IntPtr enumerator = IntPtr.Zero;
            IntPtr device = IntPtr.Zero;
            try
            {
                var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
                var enumIid = new Guid("A95664D2-9614-4F35-A746-DE8DB63617E6");
                if (CoCreateInstance(ref clsid, IntPtr.Zero, 23,
                        ref enumIid, out enumerator) < 0)
                    return IntPtr.Zero;
                var getDefault = Vtable<GetDefaultEndpointDelegate>(
                    enumerator, 4);
                if (getDefault(enumerator, 0, 0, out device) < 0
                    || device == IntPtr.Zero)
                    return IntPtr.Zero;
                var clientIid = new Guid(
                    "1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
                var activate = Vtable<DeviceActivateDelegate>(device, 3);
                if (activate(device, ref clientIid, 23, IntPtr.Zero,
                        out IntPtr client) < 0 || client == IntPtr.Zero)
                    return IntPtr.Zero;
                var getMix = Vtable<GetMixFormatDelegate>(client, 8);
                if (getMix(client, out formatPtr) < 0
                    || formatPtr == IntPtr.Zero)
                {
                    Marshal.Release(client);
                    return IntPtr.Zero;
                }
                format = Marshal.PtrToStructure<WaveFormat>(formatPtr);
                if (format.Tag == 65534 && format.ExtraSize >= 22)
                {
                    // SubFormat GUID starts with the real format tag.
                    format.Tag = (ushort)Marshal.ReadInt16(formatPtr, 24);
                }
                return client;
            }
            catch { return IntPtr.Zero; }
            finally
            {
                if (device != IntPtr.Zero) Marshal.Release(device);
                if (enumerator != IntPtr.Zero) Marshal.Release(enumerator);
            }
        }

        // ---- raw vtable calls, RCW query interface is unreliable
        // on process loopback objects ----

        private static T Vtable<T>(IntPtr obj, int slot) where T : Delegate
        {
            IntPtr vtable = Marshal.ReadIntPtr(obj);
            IntPtr fn = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer<T>(fn);
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetActivateResultDelegate(IntPtr self,
            out int activateResult, out IntPtr activated);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int InitializeDelegate(IntPtr self, int shareMode,
            uint streamFlags, long bufferDuration, long periodicity,
            IntPtr format, IntPtr sessionGuid);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SimpleDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetEventHandleDelegate(IntPtr self,
            IntPtr eventHandle);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetServiceDelegate(IntPtr self, ref Guid iid,
            out IntPtr service);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetMixFormatDelegate(IntPtr self,
            out IntPtr format);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDefaultEndpointDelegate(IntPtr self,
            int dataFlow, int role, out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DeviceActivateDelegate(IntPtr self, ref Guid iid,
            uint context, IntPtr activationParams, out IntPtr obj);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetBufferDelegate(IntPtr self, out IntPtr data,
            out uint frames, out uint flags, out long devicePosition,
            out long qpcPosition);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReleaseBufferDelegate(IntPtr self, uint frames);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetNextPacketDelegate(IntPtr self,
            out uint frames);

        private static int CallInitialize(IntPtr client, int share,
            uint flags, long buffer, long period, IntPtr format,
            IntPtr session) =>
            Vtable<InitializeDelegate>(client, 3)(
                client, share, flags, buffer, period, format, session);

        private static int CallSetEventHandle(IntPtr client, IntPtr handle) =>
            Vtable<SetEventHandleDelegate>(client, 13)(client, handle);

        private static int CallGetService(IntPtr client, ref Guid iid,
            out IntPtr service) =>
            Vtable<GetServiceDelegate>(client, 14)(client, ref iid,
                out service);

        private static int CallStart(IntPtr client) =>
            Vtable<SimpleDelegate>(client, 10)(client);

        private static int CallStop(IntPtr client) =>
            Vtable<SimpleDelegate>(client, 11)(client);

        private static int CallGetBuffer(IntPtr capture, out IntPtr data,
            out uint frames, out uint flags) =>
            Vtable<GetBufferDelegate>(capture, 3)(capture, out data,
                out frames, out flags, out _, out _);

        private static int CallReleaseBuffer(IntPtr capture, uint frames) =>
            Vtable<ReleaseBufferDelegate>(capture, 4)(capture, frames);

        private static int CallGetNextPacket(IntPtr capture,
            out uint frames) =>
            Vtable<GetNextPacketDelegate>(capture, 5)(capture, out frames);
    }
}
