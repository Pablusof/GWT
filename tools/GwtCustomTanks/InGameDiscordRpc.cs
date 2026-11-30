using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GwtCustomTanks
{
    /// <summary>
    /// Zero-dependency CLR 2.0 / Unity 5.6 Discord Rich Presence IPC client over Windows named pipes
    /// (\\.\pipe\discord-ipc-0..9) using kernel32 P/Invoke so Discord shows the game directly from Tank.exe
    /// with no external launcher required.
    /// </summary>
    internal static class InGameDiscordRpc
    {
        private const string ClientId = "1442716790676262962";
        private const string BannerUrl = "https://raw.githubusercontent.com/Pablusof/GWT/main/GwtLauncher/Assets/hero_banner.jpg";

        private const int OpHandshake = 0;
        private const int OpFrame = 1;
        private const int OpClose = 2;
        private const int OpPing = 3;
        private const int OpPong = 4;

        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint OpenExisting = 3;
        private static readonly IntPtr InvalidHandle = new IntPtr(-1);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(
            IntPtr hFile,
            byte[] lpBuffer,
            uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(
            IntPtr hFile,
            byte[] lpBuffer,
            uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PeekNamedPipe(
            IntPtr hNamedPipe,
            IntPtr lpBuffer,
            uint nBufferSize,
            IntPtr lpBytesRead,
            out uint lpTotalBytesAvail,
            IntPtr lpBytesLeftThisMessage);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static readonly object Sync = new object();
        private static Thread _thread;
        private static volatile bool _stopRequested;
        private static IntPtr _activePipe = InvalidHandle;
        private static long _sessionStartUnix;

        public static void StartOnce()
        {
            Monitor.Enter(Sync);
            try
            {
                if (_thread != null) return;
                _stopRequested = false;
                _sessionStartUnix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                _thread = new Thread(WorkerLoop);
                _thread.IsBackground = true;
                _thread.Name = "GwtInGameDiscordRpc";
                _thread.Start();
            }
            finally
            {
                Monitor.Exit(Sync);
            }
        }

        public static void Shutdown()
        {
            _stopRequested = true;
            IntPtr h;
            Monitor.Enter(Sync);
            try
            {
                h = _activePipe;
                _activePipe = InvalidHandle;
            }
            finally
            {
                Monitor.Exit(Sync);
            }
            if (h != InvalidHandle && h != IntPtr.Zero)
            {
                try
                {
                    int pid = Process.GetCurrentProcess().Id;
                    string clearJson = "{\"cmd\":\"SET_ACTIVITY\",\"args\":{\"pid\":" + pid + ",\"activity\":null},\"nonce\":\"clear\"}";
                    WriteFrame(h, OpFrame, clearJson);
                }
                catch { }
                try { CloseHandle(h); } catch { }
            }
        }

        private static void WorkerLoop()
        {
            int pid = Process.GetCurrentProcess().Id;
            while (!_stopRequested)
            {
                IntPtr pipe = TryOpenDiscordPipe();
                if (pipe == InvalidHandle || pipe == IntPtr.Zero)
                {
                    SleepInterruptible(5000);
                    continue;
                }

                Monitor.Enter(Sync);
                try { _activePipe = pipe; }
                finally { Monitor.Exit(Sync); }
                try
                {
                    string hs = "{\"v\":1,\"client_id\":\"" + ClientId + "\"}";
                    if (!WriteFrame(pipe, OpHandshake, hs))
                        throw new Exception("handshake write failed");

                    int op;
                    string resp;
                    if (!ReadFrame(pipe, out op, out resp) || op == OpClose)
                        throw new Exception("handshake read failed");

                    // Minimal clean game presence (no extra subtitles, just game name + timer + artwork)
                    string nonce = Guid.NewGuid().ToString("N");
                    string setJson =
                        "{\"cmd\":\"SET_ACTIVITY\",\"args\":{\"pid\":" + pid +
                        ",\"activity\":{\"timestamps\":{\"start\":" + _sessionStartUnix +
                        "},\"assets\":{\"large_image\":\"" + BannerUrl +
                        "\",\"large_text\":\"Ground War: Tanks\"}}},\"nonce\":\"" + nonce + "\"}";

                    if (!WriteFrame(pipe, OpFrame, setJson))
                        throw new Exception("activity write failed");

                    while (!_stopRequested)
                    {
                        uint avail;
                        if (!PeekNamedPipe(pipe, IntPtr.Zero, 0, IntPtr.Zero, out avail, IntPtr.Zero))
                            break;

                        if (avail >= 8)
                        {
                            int inOp;
                            string inJson;
                            if (!ReadFrame(pipe, out inOp, out inJson))
                                break;
                            if (inOp == OpClose)
                                break;
                            if (inOp == OpPing)
                                WriteFrame(pipe, OpPong, inJson);
                        }
                        else
                        {
                            Thread.Sleep(500);
                        }
                    }
                }
                catch
                {
                    // Reconnect silently if Discord closes/restarts
                }
                finally
                {
                    Monitor.Enter(Sync);
                    try
                    {
                        if (_activePipe == pipe) _activePipe = InvalidHandle;
                    }
                    finally
                    {
                        Monitor.Exit(Sync);
                    }
                    try { CloseHandle(pipe); } catch { }
                }

                if (!_stopRequested)
                    SleepInterruptible(5000);
            }
        }

        private static IntPtr TryOpenDiscordPipe()
        {
            for (int i = 0; i < 10; i++)
            {
                if (_stopRequested) return InvalidHandle;
                string name = "\\\\.\\pipe\\discord-ipc-" + i;
                IntPtr h = CreateFileW(name, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
                if (h != InvalidHandle && h != IntPtr.Zero)
                    return h;
            }
            return InvalidHandle;
        }

        private static bool WriteFrame(IntPtr pipe, int opcode, string json)
        {
            byte[] payload = Encoding.UTF8.GetBytes(json);
            byte[] buf = new byte[8 + payload.Length];
            WriteInt32LE(buf, 0, opcode);
            WriteInt32LE(buf, 4, payload.Length);
            Buffer.BlockCopy(payload, 0, buf, 8, payload.Length);

            uint written;
            return WriteFile(pipe, buf, (uint)buf.Length, out written, IntPtr.Zero) && written == (uint)buf.Length;
        }

        private static bool ReadFrame(IntPtr pipe, out int opcode, out string json)
        {
            opcode = 0;
            json = string.Empty;
            byte[] hdr = new byte[8];
            if (!ReadExact(pipe, hdr, 8)) return false;

            opcode = ReadInt32LE(hdr, 0);
            int len = ReadInt32LE(hdr, 4);
            if (len < 0 || len > 1024 * 1024) return false;
            if (len == 0) return true;

            byte[] body = new byte[len];
            if (!ReadExact(pipe, body, len)) return false;
            json = Encoding.UTF8.GetString(body);
            return true;
        }

        private static bool ReadExact(IntPtr pipe, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                byte[] chunk = offset == 0 ? buffer : new byte[count - offset];
                uint read;
                if (!ReadFile(pipe, chunk, (uint)(count - offset), out read, IntPtr.Zero) || read == 0)
                    return false;
                if (offset > 0)
                    Buffer.BlockCopy(chunk, 0, buffer, offset, (int)read);
                offset += (int)read;
            }
            return true;
        }

        private static void WriteInt32LE(byte[] buf, int offset, int value)
        {
            buf[offset] = (byte)(value & 0xFF);
            buf[offset + 1] = (byte)((value >> 8) & 0xFF);
            buf[offset + 2] = (byte)((value >> 16) & 0xFF);
            buf[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static int ReadInt32LE(byte[] buf, int offset)
        {
            return (buf[offset])
                 | (buf[offset + 1] << 8)
                 | (buf[offset + 2] << 16)
                 | (buf[offset + 3] << 24);
        }

        private static void SleepInterruptible(int totalMs)
        {
            int elapsed = 0;
            while (!_stopRequested && elapsed < totalMs)
            {
                Thread.Sleep(250);
                elapsed += 250;
            }
        }
    }
}
