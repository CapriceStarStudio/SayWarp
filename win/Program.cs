using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("SayWarp")]
[assembly: AssemblyDescription("Cross-computer voice-text portal for Mac <-> Windows")]
[assembly: AssemblyProduct("SayWarp")]
[assembly: AssemblyVersion("0.1.3.0")]
[assembly: AssemblyFileVersion("0.1.3.0")]

public enum SayWarpOpenErrorCode
{
    InvalidFrame,
    ReplayDetected,
    MacMismatch,
    DecryptionFailed
}

public sealed class SayWarpCryptoException : Exception
{
    private readonly SayWarpOpenErrorCode _code;

    public SayWarpOpenErrorCode Code
    {
        get { return _code; }
    }

    public SayWarpCryptoException(SayWarpOpenErrorCode code, string message)
        : base(message)
    {
        _code = code;
    }

    public SayWarpCryptoException(SayWarpOpenErrorCode code, string message, Exception inner)
        : base(message, inner)
    {
        _code = code;
    }
}

public sealed class SayWarpCryptoWin
{
    public const byte DirMacToWin = 0x01;
    public const byte DirWinToMac = 0x02;

    private readonly byte[] _encKey;
    private readonly byte[] _macKey;
    private ulong _sendSeq = 0;
    private ulong _lastRecvSeq = 0;
    private readonly object _seqLock = new object();

    public SayWarpCryptoWin(byte[] encKey, byte[] macKey)
    {
        _encKey = encKey;
        _macKey = macKey;
    }

    public static string NormalizeCode(string code)
    {
        return (code ?? "").Trim().ToUpperInvariant();
    }

    public static string GeneratePairingCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        byte[] raw = RandomBytes(8);
        var sb = new StringBuilder(9);
        for (int i = 0; i < 8; i++)
        {
            if (i == 4) sb.Append('-');
            sb.Append(alphabet[raw[i] % alphabet.Length]);
        }
        return sb.ToString();
    }

    public static string GenerateDeviceId()
    {
        byte[] raw = RandomBytes(16);
        return BitConverter.ToString(raw).Replace("-", "").ToLowerInvariant();
    }

    public static byte[] RandomBytes(int count)
    {
        var buf = new byte[count];
        using (var rng = new RNGCryptoServiceProvider())
        {
            rng.GetBytes(buf);
        }
        return buf;
    }

    public static byte[] HmacSha256(byte[] key, byte[] data)
    {
        using (var h = new HMACSHA256(key))
        {
            return h.ComputeHash(data);
        }
    }

    private static byte[] DerivePbkdf2Sha256(string pairingCode, string saltText, int iterations)
    {
        byte[] keyData = Encoding.UTF8.GetBytes(NormalizeCode(pairingCode));
        byte[] salt = Encoding.UTF8.GetBytes(saltText);
        byte[] saltBlock = new byte[salt.Length + 4];
        Buffer.BlockCopy(salt, 0, saltBlock, 0, salt.Length);
        saltBlock[salt.Length + 3] = 0x01;

        using (var hmac = new HMACSHA256(keyData))
        {
            byte[] u = hmac.ComputeHash(saltBlock);
            byte[] result = new byte[u.Length];
            Buffer.BlockCopy(u, 0, result, 0, u.Length);

            for (int iter = 2; iter <= iterations; iter++)
            {
                u = hmac.ComputeHash(u);
                for (int i = 0; i < result.Length; i++)
                {
                    result[i] ^= u[i];
                }
            }
            return result;
        }
    }

    /// v2 标准 PBKDF2-HMAC-SHA256 单块 32 字节（10,000 轮），供 v2 向量自检使用
    public static byte[] DeriveMasterKey(string pairingCode)
    {
        return DerivePbkdf2Sha256(pairingCode, "SayWarp-v2-Salt", 10000);
    }

    /// v3 配对阶段 PBKDF2-HMAC-SHA256 单块 32 字节（200,000 轮）
    public static byte[] DeriveMasterKeyV3Pair(string pairingCode)
    {
        return DerivePbkdf2Sha256(pairingCode, "SayWarp-v3-Pair", 200000);
    }

    private static void DeriveSessionWithVersion(
        byte[] masterKey,
        byte[] serverNonce,
        byte[] clientNonce,
        string versionSuffix,
        out SayWarpCryptoWin crypto,
        out byte[] sessionSeed,
        out byte[] encKey,
        out byte[] macKey,
        out byte[] expectedClientProof,
        out byte[] serverProof)
    {
        byte[] combined = Concat(serverNonce, clientNonce);
        sessionSeed = HmacSha256(masterKey, combined);
        encKey = HmacSha256(sessionSeed, Encoding.UTF8.GetBytes("saywarp-enc-" + versionSuffix));
        macKey = HmacSha256(sessionSeed, Encoding.UTF8.GetBytes("saywarp-mac-" + versionSuffix));

        expectedClientProof = HmacSha256(macKey, Concat(Encoding.UTF8.GetBytes("client-auth-" + versionSuffix), combined));
        serverProof = HmacSha256(macKey, Concat(Encoding.UTF8.GetBytes("server-auth-" + versionSuffix), combined));
        crypto = new SayWarpCryptoWin(encKey, macKey);
    }

    public static void DeriveSessionDetails(
        byte[] masterKey,
        byte[] serverNonce,
        byte[] clientNonce,
        out SayWarpCryptoWin crypto,
        out byte[] sessionSeed,
        out byte[] encKey,
        out byte[] macKey,
        out byte[] expectedClientProof,
        out byte[] serverProof)
    {
        DeriveSessionWithVersion(
            masterKey, serverNonce, clientNonce, "v2",
            out crypto, out sessionSeed, out encKey, out macKey,
            out expectedClientProof, out serverProof);
    }

    public static void DeriveSession(
        byte[] masterKey,
        byte[] serverNonce,
        byte[] clientNonce,
        out SayWarpCryptoWin crypto,
        out byte[] expectedClientProof,
        out byte[] serverProof)
    {
        byte[] sessionSeed;
        byte[] encKey;
        byte[] macKey;
        DeriveSessionDetails(
            masterKey,
            serverNonce,
            clientNonce,
            out crypto,
            out sessionSeed,
            out encKey,
            out macKey,
            out expectedClientProof,
            out serverProof);
    }

    public static void DeriveSessionDetailsV3(
        byte[] masterKey,
        byte[] serverNonce,
        byte[] clientNonce,
        out SayWarpCryptoWin crypto,
        out byte[] sessionSeed,
        out byte[] encKey,
        out byte[] macKey,
        out byte[] expectedClientProof,
        out byte[] serverProof)
    {
        DeriveSessionWithVersion(
            masterKey, serverNonce, clientNonce, "v3",
            out crypto, out sessionSeed, out encKey, out macKey,
            out expectedClientProof, out serverProof);
    }

    public static void DeriveSessionV3(
        byte[] masterKey,
        byte[] serverNonce,
        byte[] clientNonce,
        out SayWarpCryptoWin crypto,
        out byte[] expectedClientProof,
        out byte[] serverProof)
    {
        byte[] sessionSeed;
        byte[] encKey;
        byte[] macKey;
        DeriveSessionDetailsV3(
            masterKey,
            serverNonce,
            clientNonce,
            out crypto,
            out sessionSeed,
            out encKey,
            out macKey,
            out expectedClientProof,
            out serverProof);
    }

    public static bool ConstantTimeEqual(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        int diff = 0;
        for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
        return diff == 0;
    }

    public Dictionary<string, object> Seal(byte[] plaintext, byte direction)
    {
        ulong seq;
        lock (_seqLock)
        {
            _sendSeq++;
            seq = _sendSeq;
        }
        byte[] iv = RandomBytes(16);
        return SealWithIV(plaintext, direction, seq, iv);
    }

    public Dictionary<string, object> SealWithIV(byte[] plaintext, byte direction, ulong seq, byte[] iv)
    {
        if (iv == null || iv.Length != 16)
            throw new InvalidOperationException("invalid iv length");
        byte[] ct = AesEncrypt(plaintext, iv);
        byte[] mac = ComputeFrameMac(direction, seq, iv, ct);
        return new Dictionary<string, object>
        {
            { "s", seq },
            { "iv", Convert.ToBase64String(iv) },
            { "ct", Convert.ToBase64String(ct) },
            { "mac", Convert.ToBase64String(mac) }
        };
    }

    public byte[] Open(Dictionary<string, object> env, byte expectedDirection)
    {
        if (env == null || !env.ContainsKey("s") || !env.ContainsKey("iv") || !env.ContainsKey("ct") || !env.ContainsKey("mac")
            || env["s"] == null || env["iv"] == null || env["ct"] == null || env["mac"] == null)
            throw new SayWarpCryptoException(SayWarpOpenErrorCode.InvalidFrame, "invalid frame");

        ulong seq;
        byte[] iv;
        byte[] ct;
        byte[] mac;
        try
        {
            seq = Convert.ToUInt64(env["s"]);
            iv = Convert.FromBase64String(env["iv"].ToString());
            ct = Convert.FromBase64String(env["ct"].ToString());
            mac = Convert.FromBase64String(env["mac"].ToString());
        }
        catch (Exception ex)
        {
            throw new SayWarpCryptoException(SayWarpOpenErrorCode.InvalidFrame, "invalid frame encoding", ex);
        }

        if (iv.Length != 16 || ct.Length == 0 || (ct.Length % 16) != 0 || mac.Length != 32)
            throw new SayWarpCryptoException(SayWarpOpenErrorCode.InvalidFrame, "invalid frame sizes");

        lock (_seqLock)
        {
            if (seq <= _lastRecvSeq)
                throw new SayWarpCryptoException(SayWarpOpenErrorCode.ReplayDetected, "replay detected");
        }

        byte[] expectedMac = ComputeFrameMac(expectedDirection, seq, iv, ct);
        if (!ConstantTimeEqual(mac, expectedMac))
            throw new SayWarpCryptoException(SayWarpOpenErrorCode.MacMismatch, "mac mismatch");

        byte[] plaintext;
        try
        {
            plaintext = AesDecrypt(ct, iv);
        }
        catch (CryptographicException cex)
        {
            throw new SayWarpCryptoException(SayWarpOpenErrorCode.DecryptionFailed, "decryption failed", cex);
        }

        lock (_seqLock)
        {
            if (seq > _lastRecvSeq) _lastRecvSeq = seq;
        }
        return plaintext;
    }

    private byte[] ComputeFrameMac(byte direction, ulong seq, byte[] iv, byte[] ct)
    {
        byte[] header = new byte[9];
        header[0] = direction;
        for (int i = 0; i < 8; i++)
        {
            header[1 + i] = (byte)((seq >> (56 - i * 8)) & 0xFF);
        }
        return HmacSha256(_macKey, Concat(Concat(header, iv), ct));
    }

    private byte[] AesEncrypt(byte[] plaintext, byte[] iv)
    {
        using (var aes = Aes.Create())
        {
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = _encKey;
            aes.IV = iv;
            using (var enc = aes.CreateEncryptor())
            {
                return enc.TransformFinalBlock(plaintext, 0, plaintext.Length);
            }
        }
    }

    private byte[] AesDecrypt(byte[] ct, byte[] iv)
    {
        using (var aes = Aes.Create())
        {
            aes.KeySize = 256;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            aes.Key = _encKey;
            aes.IV = iv;
            using (var dec = aes.CreateDecryptor())
            {
                return dec.TransformFinalBlock(ct, 0, ct.Length);
            }
        }
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        byte[] r = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, r, 0, a.Length);
        Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
        return r;
    }
}

public static class SayWarpTrayApp
{
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion U; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx; public int dy; public uint mouseData;
        public uint dwFlags; public uint time; public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk; public ushort wScan; public uint dwFlags;
        public uint time; public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg; public ushort wParamL; public ushort wParamH;
    }

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;
    private const ushort VK_RETURN = 0x0D;
    private const int VK_LBUTTON = 0x01;
    private const int IDC_IBEAM = 32513;
    private const int CURSOR_SHOWING = 0x00000001;
    private const int SW_SHOW = 5;
    private const int SW_SHOWNOACTIVATE = 4;
    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const string ModeMacToWin = "mac_to_win";
    private const string ModeWinToMac = "win_to_mac";
    private const string ModeAuto = "auto";
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegName = "SayWarpWin";
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const long MaxLogFileBytes = 512 * 1024;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    private const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFF;
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint FILE_TYPE_UNKNOWN = 0x0000;

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorInfo(ref CURSORINFO pci);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKeyW(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr GetOpenClipboardWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetClipboardOwner();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private sealed class ActiveSession
    {
        public TcpClient Client;
        public StreamWriter Writer;
        public SayWarpCryptoWin Crypto;
        public string Peer;
    }

    private sealed class PasteJob
    {
        public string Text;
        public bool PressEnter;
        public Action<bool, string> Done;
    }

    /// 纯展示用无焦点穿透浮窗：用于在 Windows 右下角实时映射 Mac 说话内容，绝不抢占当前输入框光标
    private sealed class NoActivatePreviewForm : Form
    {
        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOPMOST = 0x00000008;
                const int WS_EX_TRANSPARENT = 0x00000020;
                const int WS_EX_TOOLWINDOW = 0x00000080;
                const int WS_EX_NOACTIVATE = 0x08000000;
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_TRANSPARENT;
                return cp;
            }
        }
    }

    /// 双缓冲动态外星喵绘图面板（嵌入胶囊左侧，零闪烁播放收发波纹与睁眼动画）
    private sealed class CatAvatarPanel : Panel
    {
        public CatAvatarPanel()
        {
            this.DoubleBuffered = true;
            this.BackColor = Color.Transparent;
        }
    }

    private sealed class PeerBinding
    {
        public string deviceId = "";
        public string deviceName = "";
        public string ltkProtected = "";
    }

    private sealed class AppConfig
    {
        public string deviceId = "";
        public int port = 38765;
        public int discoveryPort = 38766;
        public string pairingCode = "";
        public List<PeerBinding> peers = new List<PeerBinding>();
        public bool restoreClipboard = true;
        public string mode = ModeMacToWin;
        public int debounceMs = 300;
        public bool pressEnterAfterPaste = false;
        public bool allowRemoteEnter = true;
        public bool alwaysShowHud = false;
        public bool showMirrorHud = true;
        public bool requireInputFocus = true;
    }

    private static readonly BlockingCollection<PasteJob> _pasteQueue = new BlockingCollection<PasteJob>();
    private static readonly object _sessionLock = new object();
    private static readonly object _configLock = new object();
    private static readonly object _connGuardLock = new object();
    private static readonly object _logLock = new object();
    private static readonly List<string> _logHistory = new List<string>();
    private static readonly byte[] _dpapiEntropy = Encoding.UTF8.GetBytes("SayWarp-v3-LTK");

    private const int MaxPendingHandshakes = 4;
    private const int HandshakeTimeoutMs = 5000;
    private const int MaxAuthBackoffSeconds = 30;
    private static int _pendingHandshakes = 0;
    private static int _consecutiveAuthFailures = 0;
    private static long _authBackoffUntilUtcTicks = 0;
    private static long _lastPendingLimitLogTicks = 0;
    private static long _lastBackoffRejectLogTicks = 0;

    private static ActiveSession _activeSession = null;
    private static AppConfig _cfg = new AppConfig();
    private static string _configPath;
    private static string _logPath;
    private static string _exePath;
    private static bool _consoleMode;
    private static volatile bool _pairingMode = false;
    private static byte[] _pairMasterKeyV3 = null;
    private static volatile string _pasteStage = "idle";
    private static long _ignoreInputUntilTicks = 0;
    private static long _lastWinActivityTicks = 0;
    private static IntPtr _ibeamCursorHandle = IntPtr.Zero;
    private static IntPtr _ibeamFocusedHwnd = IntPtr.Zero;
    private static volatile bool _running = true;
    private static TcpListener _listener = null;

    // WinForms UI references (UI STA thread)
    private static SynchronizationContext _uiSync;
    private static NotifyIcon _trayIcon;
    private static Icon _iconWaiting;
    private static Icon _iconIdle;
    private static Icon[] _iconSendFrames;
    private static Icon[] _iconRecvFrames;
    private static System.Windows.Forms.Timer _trayAnimTimer;
    private static bool _trayAnimSending = false;
    private static int _trayAnimFrame = 0;
    private static long _trayAnimStopTicks = 0;

    private static ToolStripMenuItem _miStatus;
    private static ToolStripMenuItem _miCode;
    private static ToolStripMenuItem _miIp;
    private static ToolStripMenuItem _miModeMacToWin;
    private static ToolStripMenuItem _miModeWinToMac;
    private static ToolStripMenuItem _miModeAuto;
    private static ToolStripMenuItem _miForceMac;
    private static ToolStripMenuItem _miAlwaysShowHud;
    private static ToolStripMenuItem _miMirrorHud;
    private static ToolStripMenuItem _miRequireInput;
    private static ToolStripMenuItem _miPressEnter;
    private static ToolStripMenuItem _miAllowRemoteEnter;
    private static ToolStripMenuItem _miRestore;
    private static ToolStripMenuItem _miAutoStart;
    private static readonly Dictionary<int, ToolStripMenuItem> _debounceItems = new Dictionary<int, ToolStripMenuItem>();
    private static Form _logForm;
    private static TextBox _logBox;
    private static Form _pairingCardForm;
    private static Label _pairingTitleLabel;
    private static Label _pairingSubLabel;
    private static Label _pairingCodeLabel;
    private static Label _pairingIpLabel;
    private static Button _pairingCopyBtn;
    private static bool _isNewlyGeneratedCode = false;
    private static long _lastAuthFailPromptTicks = 0;

    // Windows -> Mac 隐形按需发件舱（win_to_mac / auto 模式下启用）
    private static Form _catchForm;
    private static IntPtr _catchFormHandle = IntPtr.Zero;
    private static CatAvatarPanel _catchCatPanel;
    private static Panel _catchDot;
    private static Label _catchTitle;
    private static Label _catchBadge;
    private static TextBox _catchInput;
    private static System.Windows.Forms.Timer _debounceTimer;
    private static System.Windows.Forms.Timer _hideHudTimer;
    private static bool _focusOnMac = false;
    private static bool _forceMacMode = false;
    private static bool _isClearingCatch = false;
    private static IntPtr _previousWinHwnd = IntPtr.Zero;
    private static bool _isConnected = false;
    private static string _connectedPeer = "";

    // Windows 右下角无焦点实时字幕映射胶囊（接收 Mac 实时语音预览用）
    private static NoActivatePreviewForm _mirrorHudForm;
    private static IntPtr _mirrorHudHandle = IntPtr.Zero;
    private static CatAvatarPanel _mirrorCatPanel;
    private static Panel _mirrorDot;
    private static Label _mirrorBadge;
    private static Label _mirrorText;
    private static System.Windows.Forms.Timer _mirrorHideTimer;
    private static long _lastPreviewSentTicks = 0;
    private static string _lastPreviewPayload = "";

    private static bool CanWinSend()
    {
        return _cfg.mode == ModeWinToMac || _cfg.mode == ModeAuto;
    }

    private static string ModeLabel(string m)
    {
        if (m == ModeWinToMac) return "Win->Mac";
        if (m == ModeAuto) return "自动双向";
        return "Mac->Win";
    }

    private static void EnsureConsoleForCli()
    {
        try
        {
            IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);
            bool hasStdOut = (hOut != IntPtr.Zero && hOut != new IntPtr(-1) && GetFileType(hOut) != FILE_TYPE_UNKNOWN);
            if (!hasStdOut)
            {
                if (!AttachConsole(ATTACH_PARENT_PROCESS))
                {
                    AllocConsole();
                }
                Stream stdOutStream = Console.OpenStandardOutput();
                if (stdOutStream != null && stdOutStream != Stream.Null)
                {
                    Console.SetOut(new StreamWriter(stdOutStream, new UTF8Encoding(false)) { AutoFlush = true });
                }
                Stream stdErrStream = Console.OpenStandardError();
                if (stdErrStream != null && stdErrStream != Stream.Null)
                {
                    Console.SetError(new StreamWriter(stdErrStream, new UTF8Encoding(false)) { AutoFlush = true });
                }
            }
            else
            {
                Console.OutputEncoding = new UTF8Encoding(false);
            }
        }
        catch { }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        bool consoleMode = false;
        bool selftestMode = false;
        string selftestPath = null;
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string raw = (args[i] ?? "").Trim();
                string a = raw.ToLowerInvariant();
                if (a == "--console" || a == "-console" || a == "/console")
                {
                    consoleMode = true;
                }
                else if (a == "--selftest" || a == "-selftest" || a == "/selftest")
                {
                    selftestMode = true;
                    if (i + 1 < args.Length)
                    {
                        selftestPath = args[i + 1];
                        i++;
                    }
                }
                else if (a.StartsWith("--selftest="))
                {
                    selftestMode = true;
                    selftestPath = raw.Substring("--selftest=".Length);
                }
            }
        }

        if (selftestMode)
        {
            EnsureConsoleForCli();
            int exitCode = SayWarpSelfTestRunner.Run(selftestPath);
            try { Console.Out.Flush(); Console.Error.Flush(); } catch { }
            return exitCode;
        }

        if (consoleMode)
        {
            try
            {
                AllocConsole();
                Console.OutputEncoding = Encoding.UTF8;
            }
            catch { }
        }

        string exePath = Application.ExecutablePath;
        string cfgPath = ResolveWritableConfigPath();
        Run(cfgPath, exePath, consoleMode);
        return 0;
    }

    private static string ResolveWritableConfigPath()
    {
        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string portable = Path.Combine(baseDir, "config.json");
        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SayWarp"
        );
        string appDataCfg = Path.Combine(appDataDir, "config.json");

        // 正式安装版（目录内存在 Inno Setup 卸载程序 unins000.exe）优先把配置存到 %AppData%\SayWarp，
        // 避免以后覆盖安装升级时丢失配对码与偏好设置；绿色便携版则直接存放在 exe 同目录。
        bool isInstalled = File.Exists(Path.Combine(baseDir, "unins000.exe"));
        if (isInstalled && !File.Exists(portable))
        {
            try { Directory.CreateDirectory(appDataDir); } catch { }
            return appDataCfg;
        }

        try
        {
            string probe = Path.Combine(baseDir, ".saywarp_write_test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return portable;
        }
        catch
        {
            try { Directory.CreateDirectory(appDataDir); } catch { }
            return appDataCfg;
        }
    }

    public static void Run(string configPath, string exePath, bool consoleMode)
    {
        bool createdNew;
        using (var mutex = new Mutex(true, "Local\\SayWarpWin_SingleInstance_v2", out createdNew))
        {
            if (!createdNew)
            {
                if (consoleMode)
                    Console.WriteLine("SayWarp 已在运行中。");
                else
                    MessageBox.Show("SayWarp 已在后台运行，请在任务栏右下角系统托盘中查看外星喵图标。", "SayWarp", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            _configPath = configPath;
            string cfgDir = Path.GetDirectoryName(configPath);
            _logPath = Path.Combine(string.IsNullOrEmpty(cfgDir) ? AppDomain.CurrentDomain.BaseDirectory : cfgDir, "saywarp.log");
            _exePath = exePath;
            _consoleMode = consoleMode;

            LoadOrInitConfig();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var hiddenForm = new Form { ShowInTaskbar = false, WindowState = FormWindowState.Minimized, Opacity = 0 };
            var _ = hiddenForm.Handle;
            _uiSync = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

            SetupCatchForm();
            SetupMirrorHudForm();
            SetupTray();

            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;

            var staPasteThread = new Thread(PasteWorkerLoop);
            staPasteThread.SetApartmentState(ApartmentState.STA);
            staPasteThread.IsBackground = true;
            staPasteThread.Start();

            var udpThread = new Thread(UdpDiscoveryLoop) { IsBackground = true };
            udpThread.Start();

            var focusThread = new Thread(FocusMonitorLoop) { IsBackground = true };
            focusThread.Start();

            var tcpThread = new Thread(TcpServerLoop) { IsBackground = true };
            tcpThread.Start();

            string lanIps = string.Join(", ", GetLanIPs());
            Log("SayWarp 双向加密引擎已启动 (v0.1.3)");
            Log("当前角色模式  : " + ModeLabel(_cfg.mode));
            Log("设备 ID       : " + _cfg.deviceId);
            Log("配对状态      : " + (_pairingMode ? "待配对（一次性配对码已就绪）" : "已绑定对端长期密钥"));
            Log("本机局域网 IP : " + lanIps);
            Log("端口 TCP/UDP  : " + _cfg.port + " / " + _cfg.discoveryPort);
            if (_pairingMode)
            {
                Log("随机配对码    : " + _cfg.pairingCode, "一次性配对码已就绪 (长度=" + _cfg.pairingCode.Length + ")");
            }
            Log("诊断日志文件  : " + _logPath);

            if (!consoleMode)
            {
                if (_pairingMode)
                {
                    _trayIcon.ShowBalloonTip(
                        5000,
                        "SayWarp 已启动（待配对）",
                        "一次性配对码: " + _cfg.pairingCode + "\n本机 IP: " + GetPrimaryLanIp(),
                        ToolTipIcon.Info
                    );
                    if (_isNewlyGeneratedCode)
                    {
                        ShowPairingCard(
                            "SayWarp 已生成全新配对码",
                            "检测到首次运行或重装，已为你自动生成随机配对码。请点击复制并粘贴到 Mac 端配对窗口（绑定成功后本卡片会自动关闭）："
                        );
                    }
                }
                else
                {
                    _trayIcon.ShowBalloonTip(
                        4000,
                        "SayWarp 已启动（端到端加密）",
                        "已绑定对端设备，等待加密连接\n本机 IP: " + GetPrimaryLanIp(),
                        ToolTipIcon.Info
                    );
                }
            }

            Application.Run();

            ShutdownAll();
            hiddenForm.Dispose();
        }
    }

    private static string LocalDeviceName()
    {
        try
        {
            string name = Environment.MachineName;
            return string.IsNullOrEmpty(name) ? "Windows" : name;
        }
        catch
        {
            return "Windows";
        }
    }

    private static string ProtectLtk(byte[] ltk)
    {
        if (ltk == null || ltk.Length != 32) return "";
        byte[] protectedBytes = ProtectedData.Protect(ltk, _dpapiEntropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    private static byte[] UnprotectLtk(string protectedB64)
    {
        if (string.IsNullOrEmpty(protectedB64)) return null;
        try
        {
            byte[] protectedBytes = Convert.FromBase64String(protectedB64);
            byte[] raw = ProtectedData.Unprotect(protectedBytes, _dpapiEntropy, DataProtectionScope.CurrentUser);
            if (raw == null || raw.Length != 32) return null;
            return raw;
        }
        catch (Exception ex)
        {
            Log("读取长期密钥失败（将回退待配对）: " + ex.Message);
            return null;
        }
    }

    private static string NormalizeMode(string raw)
    {
        if (raw == ModeWinToMac) return ModeWinToMac;
        if (raw == ModeAuto) return ModeAuto;
        return ModeMacToWin;
    }

    private static void LoadOrInitConfig()
    {
        var ser = new JavaScriptSerializer();
        bool changed = false;
        lock (_configLock)
        {
            if (File.Exists(_configPath))
            {
                try
                {
                    string raw = File.ReadAllText(_configPath, Encoding.UTF8);
                    var dict = ser.Deserialize<Dictionary<string, object>>(raw);
                    if (dict != null)
                    {
                        if (dict.ContainsKey("deviceId") && dict["deviceId"] != null) _cfg.deviceId = dict["deviceId"].ToString().Trim();
                        if (dict.ContainsKey("port") && dict["port"] != null) _cfg.port = Convert.ToInt32(dict["port"]);
                        if (dict.ContainsKey("discoveryPort") && dict["discoveryPort"] != null) _cfg.discoveryPort = Convert.ToInt32(dict["discoveryPort"]);
                        if (dict.ContainsKey("restoreClipboard") && dict["restoreClipboard"] != null) _cfg.restoreClipboard = Convert.ToBoolean(dict["restoreClipboard"]);
                        if (dict.ContainsKey("pairingCode") && dict["pairingCode"] != null) _cfg.pairingCode = SayWarpCryptoWin.NormalizeCode(dict["pairingCode"].ToString());
                        if (dict.ContainsKey("mode") && dict["mode"] != null) _cfg.mode = NormalizeMode(dict["mode"].ToString());
                        if (dict.ContainsKey("debounceMs") && dict["debounceMs"] != null) _cfg.debounceMs = Math.Max(80, Convert.ToInt32(dict["debounceMs"]));
                        if (dict.ContainsKey("pressEnterAfterPaste") && dict["pressEnterAfterPaste"] != null) _cfg.pressEnterAfterPaste = Convert.ToBoolean(dict["pressEnterAfterPaste"]);
                        if (dict.ContainsKey("allowRemoteEnter") && dict["allowRemoteEnter"] != null) _cfg.allowRemoteEnter = Convert.ToBoolean(dict["allowRemoteEnter"]);
                        if (dict.ContainsKey("alwaysShowHud") && dict["alwaysShowHud"] != null) _cfg.alwaysShowHud = Convert.ToBoolean(dict["alwaysShowHud"]);
                        if (dict.ContainsKey("showMirrorHud") && dict["showMirrorHud"] != null) _cfg.showMirrorHud = Convert.ToBoolean(dict["showMirrorHud"]);
                        if (dict.ContainsKey("requireInputFocus") && dict["requireInputFocus"] != null) _cfg.requireInputFocus = Convert.ToBoolean(dict["requireInputFocus"]);

                        if (dict.ContainsKey("peers") && dict["peers"] is System.Collections.IList)
                        {
                            _cfg.peers.Clear();
                            var list = (System.Collections.IList)dict["peers"];
                            for (int i = 0; i < list.Count; i++)
                            {
                                var item = list[i] as Dictionary<string, object>;
                                if (item == null) continue;
                                string pid = item.ContainsKey("deviceId") && item["deviceId"] != null ? item["deviceId"].ToString().Trim() : "";
                                string pname = item.ContainsKey("deviceName") && item["deviceName"] != null ? item["deviceName"].ToString() : "";
                                string pkey = item.ContainsKey("ltkProtected") && item["ltkProtected"] != null ? item["ltkProtected"].ToString() : "";
                                if (!string.IsNullOrEmpty(pid) && !string.IsNullOrEmpty(pkey))
                                {
                                    _cfg.peers.Add(new PeerBinding
                                    {
                                        deviceId = pid,
                                        deviceName = pname,
                                        ltkProtected = pkey
                                    });
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log("读取配置失败，将重建默认配置: " + ex.Message);
                }
            }

            if (string.IsNullOrEmpty(_cfg.deviceId))
            {
                _cfg.deviceId = SayWarpCryptoWin.GenerateDeviceId();
                changed = true;
            }
            if (string.IsNullOrEmpty(_cfg.pairingCode) || _cfg.pairingCode == "OINK-VOICE-RELAY")
            {
                _cfg.pairingCode = SayWarpCryptoWin.GeneratePairingCode();
                _isNewlyGeneratedCode = true;
                changed = true;
            }

            bool hasValidBoundPeer = false;
            if (_cfg.peers.Count > 0)
            {
                byte[] testLtk = UnprotectLtk(_cfg.peers[0].ltkProtected);
                if (testLtk != null)
                {
                    hasValidBoundPeer = true;
                }
                else
                {
                    _cfg.peers.Clear();
                    changed = true;
                }
            }
            _pairingMode = !hasValidBoundPeer;
            _pairMasterKeyV3 = SayWarpCryptoWin.DeriveMasterKeyV3Pair(_cfg.pairingCode);

            if (changed || !File.Exists(_configPath))
            {
                SaveConfig();
            }
        }
    }

    private static bool SaveConfig()
    {
        try
        {
            var ser = new JavaScriptSerializer();
            var sb = new StringBuilder();
            lock (_configLock)
            {
                sb.AppendLine("{");
                sb.AppendLine("  \"deviceId\": " + ser.Serialize(_cfg.deviceId) + ",");
                sb.AppendLine("  \"port\": " + _cfg.port + ",");
                sb.AppendLine("  \"discoveryPort\": " + _cfg.discoveryPort + ",");
                sb.AppendLine("  \"pairingCode\": " + ser.Serialize(_cfg.pairingCode) + ",");
                sb.AppendLine("  \"mode\": " + ser.Serialize(_cfg.mode) + ",");
                sb.AppendLine("  \"debounceMs\": " + _cfg.debounceMs + ",");
                sb.AppendLine("  \"pressEnterAfterPaste\": " + (_cfg.pressEnterAfterPaste ? "true" : "false") + ",");
                sb.AppendLine("  \"allowRemoteEnter\": " + (_cfg.allowRemoteEnter ? "true" : "false") + ",");
                sb.AppendLine("  \"alwaysShowHud\": " + (_cfg.alwaysShowHud ? "true" : "false") + ",");
                sb.AppendLine("  \"showMirrorHud\": " + (_cfg.showMirrorHud ? "true" : "false") + ",");
                sb.AppendLine("  \"requireInputFocus\": " + (_cfg.requireInputFocus ? "true" : "false") + ",");
                sb.AppendLine("  \"restoreClipboard\": " + (_cfg.restoreClipboard ? "true" : "false") + ",");
                sb.Append("  \"peers\": [");
                if (_cfg.peers != null && _cfg.peers.Count > 0)
                {
                    sb.AppendLine();
                    for (int i = 0; i < _cfg.peers.Count; i++)
                    {
                        PeerBinding p = _cfg.peers[i];
                        sb.Append("    { \"deviceId\": " + ser.Serialize(p.deviceId ?? "")
                            + ", \"deviceName\": " + ser.Serialize(p.deviceName ?? "")
                            + ", \"ltkProtected\": " + ser.Serialize(p.ltkProtected ?? "") + " }");
                        if (i < _cfg.peers.Count - 1) sb.Append(",");
                        sb.AppendLine();
                    }
                    sb.AppendLine("  ]");
                }
                else
                {
                    sb.AppendLine("]");
                }
                sb.AppendLine("}");
                File.WriteAllText(_configPath, sb.ToString(), new UTF8Encoding(false));
            }
            return true;
        }
        catch (Exception ex)
        {
            Log("保存配置失败: " + ex.Message);
            return false;
        }
    }

    private static GraphicsPath CreateRoundedRectPath(Rectangle rect, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void ApplyRoundedRegion(Form form, int radius)
    {
        using (var path = CreateRoundedRectPath(new Rectangle(0, 0, form.Width, form.Height), radius))
        {
            form.Region = new Region(path);
        }
    }

    private static readonly string[] PixelCatSprite = new string[]
    {
        "..........HHHH..........",
        "...3..2..HOOOOH..2..3...",
        "..3..2.1.HOBBOH.1.2..3..",
        "..3..2.1.HOBBOH.1.2..3..",
        "...3..2..HOOOOH..2..3...",
        "..........HRRH..........",
        "....OO.....RR.....OO....",
        "...OEEO....RR....OEEO...",
        "...OEEEOOOOOOOOOOEEEO...",
        "...OEEOSSSSSSSSSSOEEO...",
        "...OFFFFFFFFFFFFFFFFO...",
        "...OFFFWWFFFFFFWWFFFO...",
        "...OFFYYYYFFFFYYYYFFO...",
        "...OFFFYYFFFFFFYYFFFO...",
        "...OFFFFFFFMMFFFFFFFO...",
        "...OFFFFFFFFFFFFFFFFO...",
        "...OFFFFFMFMMFMFFFFFO...",
        "...OFFFFFFMFFMFFFFFFO...",
        "....OFFFFFFFFFFFFFFO....",
        ".....OOOOOOOOOOOOOO....."
    };

    /// 统一绘制像素风 C 款黑曜石薄荷青方团子外星喵 + 像素收发波纹（与 Mac 端及 AppIcon 100% 像素统一）
    /// wavePhase = 0 表示待机平切微眯像素眼；1..3 表示发射(outward)或接收(inward)睁大圆眼 + 像素信号波纹
    private static void DrawCatGraphic(Graphics g, float width, float height, Color accentColor, int wavePhase, bool outward, bool trayOptimized)
    {
        g.SmoothingMode = SmoothingMode.None;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;

        const int cols = 24;
        const int rows = 20;
        float cell = Math.Min(width / cols, height / rows);
        if (!trayOptimized && cell >= 1.5f)
        {
            cell = (float)Math.Floor(cell);
        }
        float totalW = cell * cols;
        float totalH = cell * rows;
        float ox = (float)Math.Floor((width - totalW) * 0.5f);
        float oy = (float)Math.Floor((height - totalH) * 0.5f);

        bool active = (wavePhase >= 1 && wavePhase <= 3);
        int activeRing = active ? (outward ? wavePhase : (4 - wavePhase)) : 0;

        Color fillCol = Color.FromArgb(248, 31, 37, 52);
        Color shadeCol = Color.FromArgb(248, 41, 50, 70);
        Color earCol = Color.FromArgb(245, 46, 110, 107);
        Color rodCol = Color.FromArgb(245, 94, 110, 133);
        Color brightCol = Color.FromArgb(255, 214, 255, 245);
        Color haloCol = Color.FromArgb(active ? 105 : 62, accentColor);
        Color waveDimCol = Color.FromArgb(115, accentColor);

        using (var bAccent = new SolidBrush(accentColor))
        using (var bFill = new SolidBrush(fillCol))
        using (var bShade = new SolidBrush(shadeCol))
        using (var bEar = new SolidBrush(earCol))
        using (var bRod = new SolidBrush(rodCol))
        using (var bBright = new SolidBrush(brightCol))
        using (var bHalo = new SolidBrush(haloCol))
        using (var bWaveDim = new SolidBrush(waveDimCol))
        {
            float pad = trayOptimized ? 0.15f : 0.05f;
            for (int r = 0; r < rows; r++)
            {
                string rowStr = PixelCatSprite[r];
                float py = oy + r * cell;
                for (int c = 0; c < cols; c++)
                {
                    char ch = rowStr[c];
                    if (ch == '.') continue;

                    Brush brush = null;
                    if (ch == 'O' || ch == 'Y' || ch == 'M') brush = bAccent;
                    else if (ch == 'B') brush = bBright;
                    else if (ch == 'H') brush = bHalo;
                    else if (ch == 'R') brush = bRod;
                    else if (ch == 'F') brush = bFill;
                    else if (ch == 'S') brush = bShade;
                    else if (ch == 'E') brush = bEar;
                    else if (ch == 'W') brush = active ? bAccent : bFill;
                    else if (ch == '1' || ch == '2' || ch == '3')
                    {
                        if (activeRing > 0)
                        {
                            int ring = (int)(ch - '0');
                            bool show = outward ? (ring <= activeRing) : (ring == activeRing || ring == activeRing + 1);
                            if (show) brush = (ring == activeRing) ? bAccent : bWaveDim;
                        }
                    }

                    if (brush != null)
                    {
                        g.FillRectangle(brush, ox + c * cell, py, cell + pad, cell + pad);
                    }
                }
            }
        }
    }

    private static Icon CreateCatTrayIcon(Color accentColor, int wavePhase, bool outward)
    {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            DrawCatGraphic(g, 32.0f, 32.0f, accentColor, wavePhase, outward, true);

            IntPtr hIcon = bmp.GetHicon();
            try
            {
                return (Icon)Icon.FromHandle(hIcon).Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }
    }

    private static void PaintCapsuleCat(Graphics g, Control host)
    {
        bool animating = (_trayAnimTimer != null && _trayAnimTimer.Enabled);
        Color accent = animating
            ? (_trayAnimSending ? Color.FromArgb(74, 242, 197) : Color.FromArgb(56, 224, 255))
            : (_isConnected ? Color.FromArgb(74, 242, 197) : Color.FromArgb(245, 178, 56));
        int phase = animating ? (_trayAnimFrame + 1) : 0;
        DrawCatGraphic(g, host.Width, host.Height, accent, phase, _trayAnimSending, false);
    }

    private static void InvalidateCapsuleCats()
    {
        if (_catchCatPanel != null && !_catchCatPanel.IsDisposed) _catchCatPanel.Invalidate();
        if (_mirrorCatPanel != null && !_mirrorCatPanel.IsDisposed) _mirrorCatPanel.Invalidate();
    }

    private static void StartTrayAnimation(bool sending, int durationMs)
    {
        if (_trayIcon == null || _trayAnimTimer == null) return;
        bool wasRunning = _trayAnimTimer.Enabled && (_trayAnimSending == sending);
        _trayAnimSending = sending;
        _trayAnimStopTicks = DateTime.UtcNow.AddMilliseconds(durationMs).Ticks;
        if (!wasRunning)
        {
            _trayAnimFrame = 0;
            _trayIcon.Icon = sending ? _iconSendFrames[0] : _iconRecvFrames[0];
            _trayAnimTimer.Start();
            InvalidateCapsuleCats();
        }
    }

    private static void SetupCatchForm()
    {
        _catchForm = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            ShowInTaskbar = false,
            TopMost = true,
            Width = 344,
            Height = 74,
            BackColor = Color.FromArgb(20, 24, 34),
            Opacity = 0.01
        };
        ApplyRoundedRegion(_catchForm, 14);
        _catchForm.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = CreateRoundedRectPath(new Rectangle(0, 0, _catchForm.Width - 1, _catchForm.Height - 1), 14))
            using (var border = new Pen(Color.FromArgb(150, 74, 242, 197), 1.5f))
            {
                e.Graphics.DrawPath(border, path);
            }
        };

        var wa = Screen.PrimaryScreen.WorkingArea;
        _catchForm.Location = new Point(wa.Right - _catchForm.Width - 20, wa.Bottom - _catchForm.Height - 20);

        _catchCatPanel = new CatAvatarPanel
        {
            Left = 10,
            Top = 16,
            Width = 44,
            Height = 42
        };
        _catchCatPanel.Paint += (s, e) => PaintCapsuleCat(e.Graphics, _catchCatPanel);

        _catchDot = new Panel
        {
            Left = 62,
            Top = 14,
            Width = 7,
            Height = 7,
            BackColor = Color.FromArgb(74, 242, 197)
        };

        _catchTitle = new Label
        {
            Left = 74,
            Top = 10,
            Width = 165,
            Height = 18,
            Text = "SayWarp -> Mac",
            ForeColor = Color.FromArgb(74, 242, 197),
            Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
            BackColor = Color.Transparent
        };

        _catchBadge = new Label
        {
            Left = 242,
            Top = 11,
            Width = 88,
            Height = 16,
            Text = "就绪",
            TextAlign = ContentAlignment.TopRight,
            ForeColor = Color.FromArgb(172, 184, 202),
            Font = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Regular),
            BackColor = Color.Transparent
        };

        var inputContainer = new Panel
        {
            Left = 62,
            Top = 34,
            Width = 268,
            Height = 28,
            BackColor = Color.FromArgb(35, 42, 58)
        };

        _catchInput = new TextBox
        {
            Left = 8,
            Top = 5,
            Width = 252,
            Height = 20,
            BorderStyle = BorderStyle.None,
            Multiline = true,
            AcceptsReturn = false,
            BackColor = Color.FromArgb(35, 42, 58),
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular)
        };
        _catchInput.TextChanged += (s, e) => OnCatchTextChanged();

        inputContainer.Controls.Add(_catchInput);
        _catchForm.Controls.Add(_catchCatPanel);
        _catchForm.Controls.Add(_catchDot);
        _catchForm.Controls.Add(_catchTitle);
        _catchForm.Controls.Add(_catchBadge);
        _catchForm.Controls.Add(inputContainer);

        _catchFormHandle = _catchForm.Handle;

        _debounceTimer = new System.Windows.Forms.Timer { Interval = Math.Max(80, _cfg.debounceMs) };
        _debounceTimer.Tick += (s, e) =>
        {
            _debounceTimer.Stop();
            FlushWinCatchText();
        };

        _hideHudTimer = new System.Windows.Forms.Timer { Interval = 1200 };
        _hideHudTimer.Tick += (s, e) =>
        {
            _hideHudTimer.Stop();
            if (!_cfg.alwaysShowHud && _catchInput != null && string.IsNullOrEmpty(_catchInput.Text))
            {
                _catchForm.Opacity = 0.01;
            }
        };
    }

    /// 初始化 Windows 右下角无焦点实时字幕映射胶囊（统一圆角黑曜石 + 左侧动效外星喵，绝不抢焦点、鼠标穿透）
    private static void SetupMirrorHudForm()
    {
        _mirrorHudForm = new NoActivatePreviewForm
        {
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            ShowInTaskbar = false,
            TopMost = true,
            Width = 344,
            Height = 74,
            BackColor = Color.FromArgb(20, 24, 34),
            Opacity = 0.95
        };
        ApplyRoundedRegion(_mirrorHudForm, 14);
        _mirrorHudForm.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = CreateRoundedRectPath(new Rectangle(0, 0, _mirrorHudForm.Width - 1, _mirrorHudForm.Height - 1), 14))
            using (var border = new Pen(Color.FromArgb(150, 74, 242, 197), 1.5f))
            {
                e.Graphics.DrawPath(border, path);
            }
        };

        _mirrorCatPanel = new CatAvatarPanel
        {
            Left = 10,
            Top = 16,
            Width = 44,
            Height = 42
        };
        _mirrorCatPanel.Paint += (s, e) => PaintCapsuleCat(e.Graphics, _mirrorCatPanel);

        _mirrorDot = new Panel
        {
            Left = 62,
            Top = 14,
            Width = 7,
            Height = 7,
            BackColor = Color.FromArgb(74, 242, 197)
        };

        var header = new Label
        {
            Left = 74,
            Top = 10,
            Width = 160,
            Height = 18,
            Text = "SayWarp 实时字幕",
            ForeColor = Color.FromArgb(74, 242, 197),
            Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold),
            BackColor = Color.Transparent
        };

        _mirrorBadge = new Label
        {
            Left = 236,
            Top = 11,
            Width = 94,
            Height = 16,
            Text = "听写中...",
            TextAlign = ContentAlignment.TopRight,
            ForeColor = Color.FromArgb(172, 184, 202),
            Font = new Font("Microsoft YaHei UI", 8.0f, FontStyle.Regular),
            BackColor = Color.Transparent
        };

        _mirrorText = new Label
        {
            Left = 62,
            Top = 32,
            Width = 268,
            Height = 32,
            Text = "",
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular),
            BackColor = Color.Transparent,
            AutoEllipsis = false
        };

        _mirrorHudForm.Controls.Add(_mirrorCatPanel);
        _mirrorHudForm.Controls.Add(_mirrorDot);
        _mirrorHudForm.Controls.Add(header);
        _mirrorHudForm.Controls.Add(_mirrorBadge);
        _mirrorHudForm.Controls.Add(_mirrorText);

        _mirrorHudHandle = _mirrorHudForm.Handle;

        _mirrorHideTimer = new System.Windows.Forms.Timer { Interval = 1300 };
        _mirrorHideTimer.Tick += (s, e) =>
        {
            _mirrorHideTimer.Stop();
            HideMirrorHud();
        };
    }

    private static void ShowMirrorHud(string text, string badge, Color dotColor, int hideAfterMs)
    {
        if (!_cfg.showMirrorHud || _mirrorHudForm == null || _mirrorHudForm.IsDisposed) return;

        string clean = (text ?? "").Replace("\r", " ").Replace("\n", " ");
        if (clean.Length > 120)
        {
            clean = "…" + clean.Substring(clean.Length - 120);
        }

        // 多行自动换行测量：字数越多胶囊平滑向上增高（1~5 行），与 Mac 端一致从上往下展示，不再横向截断点点点
        var measured = TextRenderer.MeasureText(
            string.IsNullOrEmpty(clean) ? " " : clean,
            _mirrorText.Font,
            new Size(268, 400),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl
        );
        int textH = Math.Max(30, Math.Min(104, measured.Height + 6));
        int targetH = Math.Max(74, 42 + textH);

        var wa = Screen.PrimaryScreen.WorkingArea;
        bool wasVisible = _mirrorHudForm.Visible;
        if (_mirrorHudForm.Height != targetH || !wasVisible)
        {
            _mirrorHudForm.SuspendLayout();
            _mirrorHudForm.Height = targetH;
            _mirrorText.Height = textH;
            _mirrorCatPanel.Top = (targetH - _mirrorCatPanel.Height) / 2;
            _mirrorHudForm.Location = new Point(wa.Right - _mirrorHudForm.Width - 20, wa.Bottom - targetH - 20);
            ApplyRoundedRegion(_mirrorHudForm, 14);
            _mirrorHudForm.ResumeLayout(false);
        }

        _mirrorDot.BackColor = dotColor;
        _mirrorBadge.Text = badge;
        _mirrorText.Text = clean;

        if (!wasVisible)
        {
            ShowWindow(_mirrorHudHandle, SW_SHOWNOACTIVATE);
            SetWindowPos(_mirrorHudHandle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        else
        {
            _mirrorHudForm.Invalidate();
            _mirrorHudForm.Update();
        }

        _mirrorHideTimer.Stop();
        if (hideAfterMs > 0)
        {
            _mirrorHideTimer.Interval = hideAfterMs;
            _mirrorHideTimer.Start();
        }
    }

    private static void HideMirrorHud()
    {
        if (_mirrorHideTimer != null) _mirrorHideTimer.Stop();
        if (_mirrorHudForm != null && !_mirrorHudForm.IsDisposed && _mirrorHudForm.Visible)
        {
            _mirrorHudForm.Hide();
        }
    }

    private static void SendThrottledPreview(string text, string phase, bool force)
    {
        string key = phase + "|" + (text ?? "");
        long now = DateTime.UtcNow.Ticks;
        if (!force)
        {
            if (key == _lastPreviewPayload) return;
            if ((now - _lastPreviewSentTicks) < TimeSpan.FromMilliseconds(25).Ticks) return;
        }
        _lastPreviewPayload = key;
        _lastPreviewSentTicks = now;
        SendEncryptedToActiveMac(new Dictionary<string, object>
        {
            { "type", "preview" },
            { "text", text ?? "" },
            { "phase", phase }
        });
    }

    private static void PositionCatchForm()
    {
        if (_catchForm == null || _catchForm.IsDisposed) return;
        var wa = Screen.PrimaryScreen.WorkingArea;
        _catchForm.Location = new Point(wa.Right - _catchForm.Width - 18, wa.Bottom - _catchForm.Height - 18);
    }

    private static void ActivateCatchFormForMacFocus()
    {
        if (!CanWinSend()) return;
        if (!_forceMacMode)
        {
            long lastWin = Interlocked.Read(ref _lastWinActivityTicks);
            if (lastWin > 0 && (DateTime.UtcNow.Ticks - lastWin) < TimeSpan.FromMilliseconds(450).Ticks)
            {
                return;
            }
        }

        if (!_focusOnMac)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != _catchFormHandle)
            {
                _previousWinHwnd = fg;
            }
            _focusOnMac = true;
        }

        Interlocked.Exchange(ref _ignoreInputUntilTicks, DateTime.UtcNow.AddMilliseconds(350).Ticks);
        PositionCatchForm();

        _catchForm.Opacity = (_cfg.alwaysShowHud || !string.IsNullOrEmpty(_catchInput.Text)) ? 0.95 : 0.01;
        if (!_catchForm.Visible) _catchForm.Show();

        IntPtr curFg = GetForegroundWindow();
        if (curFg != _catchFormHandle)
        {
            uint dummyPid;
            uint fgTid = (curFg != IntPtr.Zero) ? GetWindowThreadProcessId(curFg, out dummyPid) : 0;
            uint myTid = GetCurrentThreadId();
            bool attached = false;
            try
            {
                if (fgTid != 0 && fgTid != myTid)
                {
                    attached = AttachThreadInput(myTid, fgTid, true);
                }
                ShowWindow(_catchFormHandle, SW_SHOW);
                SetForegroundWindow(_catchFormHandle);
                BringWindowToTop(_catchFormHandle);
            }
            finally
            {
                if (attached) AttachThreadInput(myTid, fgTid, false);
            }
        }

        _catchForm.Activate();
        _catchInput.Focus();
    }

    private static void LeaveMacFocus()
    {
        if (_forceMacMode && CanWinSend()) return;
        if (!_focusOnMac) return;

        FlushWinCatchText();
        if (_catchInput != null && string.IsNullOrEmpty(_catchInput.Text))
        {
            SendThrottledPreview("", "clear", true);
        }
        _focusOnMac = false;

        if (_catchForm != null && !_catchForm.IsDisposed)
        {
            _hideHudTimer.Stop();
            _catchForm.Opacity = 0.01;
            _catchForm.Hide();
        }

        if (_previousWinHwnd != IntPtr.Zero && _previousWinHwnd != _catchFormHandle && IsWindow(_previousWinHwnd))
        {
            try { SetForegroundWindow(_previousWinHwnd); } catch { }
        }
        _previousWinHwnd = IntPtr.Zero;
    }

    private static void OnCatchTextChanged()
    {
        if (_isClearingCatch) return;
        if (!CanWinSend()) return;
        if (!_focusOnMac && !_forceMacMode) return;

        string text = _catchInput.Text;
        if (string.IsNullOrEmpty(text)) return;

        _hideHudTimer.Stop();
        _catchForm.Opacity = 0.95;
        _catchDot.BackColor = Color.FromArgb(59, 130, 246);
        _catchTitle.Text = "接收语音中...";
        _catchBadge.Text = text.Length + " 字";
        StartTrayAnimation(true, 1800);
        SendThrottledPreview(text, "listening", false);

        _debounceTimer.Stop();
        _debounceTimer.Interval = Math.Max(80, _cfg.debounceMs);
        _debounceTimer.Start();
    }

    private static void FlushWinCatchText()
    {
        if (_catchInput == null || _catchInput.IsDisposed) return;
        _debounceTimer.Stop();

        string text = _catchInput.Text;
        if (string.IsNullOrEmpty(text)) return;

        _isClearingCatch = true;
        _catchInput.Text = "";
        _isClearingCatch = false;

        _catchDot.BackColor = Color.FromArgb(59, 130, 246);
        _catchTitle.Text = "传送到 Mac...";
        _catchBadge.Text = text.Length + " 字";
        StartTrayAnimation(true, 1800);
        _lastPreviewPayload = "";

        var preview = text.Length > 36 ? text.Substring(0, 36) + "..." : text;
        Log(
            "发送加密语音到 Mac (" + text.Length + "字): " + preview.Replace("\r", " ").Replace("\n", " "),
            "发送加密语音到 Mac (" + text.Length + "字)"
        );

        bool sent = SendEncryptedToActiveMac(new Dictionary<string, object>
        {
            { "type", "paste" },
            { "text", text },
            { "enter", _cfg.pressEnterAfterPaste }
        });
        if (!sent)
        {
            ShowCatchResult(false, "未连接 Mac");
        }
    }

    private static void ShowCatchResult(bool ok, string msg)
    {
        if (_catchForm == null || _catchForm.IsDisposed) return;
        if (ok)
        {
            _catchDot.BackColor = Color.FromArgb(52, 199, 89);
            _catchTitle.Text = "已上屏到 Mac";
            _catchBadge.Text = "成功";
            _trayAnimStopTicks = DateTime.UtcNow.AddMilliseconds(500).Ticks;
            _hideHudTimer.Stop();
            _hideHudTimer.Interval = 1200;
            _hideHudTimer.Start();
        }
        else
        {
            _catchForm.Opacity = 0.95;
            _catchDot.BackColor = Color.FromArgb(239, 68, 68);
            _catchTitle.Text = "发送到 Mac 失败";
            _catchBadge.Text = string.IsNullOrEmpty(msg) ? "请重试" : (msg.Length > 10 ? msg.Substring(0, 10) : msg);
            Log("发送到 Mac 失败: " + msg);
            _hideHudTimer.Stop();
            _hideHudTimer.Interval = 2500;
            _hideHudTimer.Start();
        }
    }

    private static void SetupTray()
    {
        Color amber = Color.FromArgb(245, 178, 56);
        Color mintCyan = Color.FromArgb(74, 242, 197);   // C 款薄荷青荧光 #4AF2C5
        Color iceCyan = Color.FromArgb(56, 224, 255);    // 接收冰青 #38E8FF

        _iconWaiting = CreateCatTrayIcon(amber, 0, true);
        _iconIdle = CreateCatTrayIcon(mintCyan, 0, true);
        _iconSendFrames = new Icon[]
        {
            CreateCatTrayIcon(mintCyan, 1, true),
            CreateCatTrayIcon(mintCyan, 2, true),
            CreateCatTrayIcon(mintCyan, 3, true)
        };
        _iconRecvFrames = new Icon[]
        {
            CreateCatTrayIcon(iceCyan, 1, false),
            CreateCatTrayIcon(iceCyan, 2, false),
            CreateCatTrayIcon(iceCyan, 3, false)
        };

        _trayAnimTimer = new System.Windows.Forms.Timer { Interval = 160 };
        _trayAnimTimer.Tick += (s, e) =>
        {
            if (DateTime.UtcNow.Ticks >= _trayAnimStopTicks)
            {
                _trayAnimTimer.Stop();
                RefreshTrayAppearance();
                InvalidateCapsuleCats();
                return;
            }
            _trayAnimFrame = (_trayAnimFrame + 1) % 3;
            if (_trayIcon != null)
            {
                _trayIcon.Icon = _trayAnimSending ? _iconSendFrames[_trayAnimFrame] : _iconRecvFrames[_trayAnimFrame];
            }
            InvalidateCapsuleCats();
        };

        var menu = new ContextMenuStrip();

        _miStatus = new ToolStripMenuItem("状态: 等待 Mac 连接...") { Enabled = false };
        _miCode = new ToolStripMenuItem("配对码: " + _cfg.pairingCode + "  (点击复制)");
        _miCode.Click += (s, e) =>
        {
            if (!_pairingMode)
            {
                _trayIcon.ShowBalloonTip(2500, "SayWarp", "当前已绑定长期密钥；如需配对新设备，请点下方「重新配对」。", ToolTipIcon.Info);
                return;
            }
            CopyToClipboardWithTip(_cfg.pairingCode, "配对码已复制，请粘贴到 Mac 端设置中。");
        };

        _miIp = new ToolStripMenuItem("本机 IP: " + GetPrimaryLanIp() + "  (点击复制)");
        _miIp.Click += (s, e) => CopyToClipboardWithTip(GetPrimaryLanIp(), "本机局域网 IP 已复制。");

        var miDirHeader = new ToolStripMenuItem("角色与传送方向（双端自动同步）") { Enabled = false };
        _miModeMacToWin = new ToolStripMenuItem("  Mac 输出 -> Windows 接收（推荐）");
        _miModeMacToWin.Click += (s, e) => ApplyMode(ModeMacToWin, true);

        _miModeWinToMac = new ToolStripMenuItem("  Windows 输出 -> Mac 接收");
        _miModeWinToMac.Click += (s, e) => ApplyMode(ModeWinToMac, true);

        _miModeAuto = new ToolStripMenuItem("  自动双向（跟随鼠标焦点自动切换）");
        _miModeAuto.Click += (s, e) => ApplyMode(ModeAuto, true);

        _miForceMac = new ToolStripMenuItem("强制锁定发往 Mac") { Checked = false, CheckOnClick = true };
        _miForceMac.CheckedChanged += (s, e) =>
        {
            if (!CanWinSend())
            {
                _miForceMac.Checked = false;
                return;
            }
            _forceMacMode = _miForceMac.Checked;
            if (_forceMacMode) ActivateCatchFormForMacFocus();
            else LeaveMacFocus();
        };

        _miAlwaysShowHud = new ToolStripMenuItem("始终显示右下角发件舱") { Checked = _cfg.alwaysShowHud, CheckOnClick = true };
        _miAlwaysShowHud.CheckedChanged += (s, e) =>
        {
            _cfg.alwaysShowHud = _miAlwaysShowHud.Checked;
            SaveConfig();
            if (CanWinSend() && (_focusOnMac || _forceMacMode))
            {
                _catchForm.Opacity = _cfg.alwaysShowHud ? 0.95 : 0.01;
            }
        };

        _miMirrorHud = new ToolStripMenuItem("右下角显示实时字幕胶囊") { Checked = _cfg.showMirrorHud, CheckOnClick = true };
        _miMirrorHud.CheckedChanged += (s, e) =>
        {
            _cfg.showMirrorHud = _miMirrorHud.Checked;
            SaveConfig();
            if (!_cfg.showMirrorHud) HideMirrorHud();
        };

        _miRequireInput = new ToolStripMenuItem("仅在聚焦输入框时唤醒语音（推荐）") { Checked = _cfg.requireInputFocus, CheckOnClick = true };
        _miRequireInput.CheckedChanged += (s, e) =>
        {
            _cfg.requireInputFocus = _miRequireInput.Checked;
            SaveConfig();
            Log("仅输入框唤醒: " + (_cfg.requireInputFocus ? "开启" : "关闭"));
            if (_cfg.requireInputFocus && !IsWindowsTextInputFocused(GetForegroundWindow()))
            {
                SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "win_blur" } });
            }
        };

        _miPressEnter = new ToolStripMenuItem("发往 Mac 后自动按回车") { Checked = _cfg.pressEnterAfterPaste, CheckOnClick = true };
        _miPressEnter.CheckedChanged += (s, e) =>
        {
            _cfg.pressEnterAfterPaste = _miPressEnter.Checked;
            SaveConfig();
        };

        _miAllowRemoteEnter = new ToolStripMenuItem("允许对端在粘贴后按回车") { Checked = _cfg.allowRemoteEnter, CheckOnClick = true };
        _miAllowRemoteEnter.CheckedChanged += (s, e) =>
        {
            _cfg.allowRemoteEnter = _miAllowRemoteEnter.Checked;
            SaveConfig();
            Log("允许对端在粘贴后按回车: " + (_cfg.allowRemoteEnter ? "开启" : "关闭"));
        };

        var miDebounceRoot = new ToolStripMenuItem("Windows 发送防抖速度");
        int[] presets = new int[] { 200, 300, 600 };
        string[] labels = new string[] { "极速 (200 ms)", "标准 (300 ms · 推荐)", "长句润色 (600 ms)" };
        for (int i = 0; i < presets.Length; i++)
        {
            int ms = presets[i];
            var sub = new ToolStripMenuItem(labels[i]);
            sub.Click += (s, e) =>
            {
                _cfg.debounceMs = ms;
                SaveConfig();
                RefreshDebounceChecks();
            };
            miDebounceRoot.DropDownItems.Add(sub);
            _debounceItems[ms] = sub;
        }

        _miRestore = new ToolStripMenuItem("粘贴后恢复原剪贴板") { Checked = _cfg.restoreClipboard, CheckOnClick = true };
        _miRestore.CheckedChanged += (s, e) =>
        {
            _cfg.restoreClipboard = _miRestore.Checked;
            SaveConfig();
            Log("恢复原剪贴板: " + (_cfg.restoreClipboard ? "开启" : "关闭"));
        };

        _miAutoStart = new ToolStripMenuItem("开机自动启动") { Checked = IsAutoStartEnabled(), CheckOnClick = true };
        _miAutoStart.CheckedChanged += (s, e) => SetAutoStart(_miAutoStart.Checked);

        var miTestMac = new ToolStripMenuItem("发送测试文字到 Mac");
        miTestMac.Click += (s, e) =>
        {
            StartTrayAnimation(true, 1200);
            bool ok = SendEncryptedToActiveMac(new Dictionary<string, object>
            {
                { "type", "paste" },
                { "text", "SayWarp 反向加密传送测试成功" },
                { "enter", false }
            });
            if (!ok) _trayIcon.ShowBalloonTip(2500, "SayWarp", "尚未连接 Mac 端。", ToolTipIcon.Warning);
        };

        var miReconnect = new ToolStripMenuItem("刷新连接（断开旧会话）");
        miReconnect.Click += (s, e) =>
        {
            Log("用户手动刷新连接，正在等待 Mac 重连...");
            DisconnectActiveSession();
        };

        var miShowCard = new ToolStripMenuItem("显示配对码卡片...");
        miShowCard.Click += (s, e) =>
        {
            if (!_pairingMode)
            {
                MessageBox.Show(
                    "当前 Windows 已绑定对端设备（使用 256 位长期密钥通信），旧配对码已失效。\n如需绑定新设备，请点击托盘菜单「重新配对（清除绑定并生成新配对码）...」。",
                    "SayWarp 设备已绑定",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information
                );
                return;
            }
            ShowPairingCard("SayWarp 配对码", "请将下方 8 位随机配对码粘贴到 Mac 端「配对码与角色设置」中：");
        };

        var miRegen = new ToolStripMenuItem("重新配对（清除绑定并生成新配对码）...");
        miRegen.Click += (s, e) => RegeneratePairingCode();

        var miLog = new ToolStripMenuItem("查看实时日志窗口");
        miLog.Click += (s, e) => ShowLogWindow();

        var miLogFile = new ToolStripMenuItem("打开诊断日志 (saywarp.log)");
        miLogFile.Click += (s, e) =>
        {
            try
            {
                if (!string.IsNullOrEmpty(_logPath))
                {
                    if (!File.Exists(_logPath)) File.WriteAllText(_logPath, "", new UTF8Encoding(false));
                    Process.Start("notepad.exe", _logPath);
                }
            }
            catch { }
        };

        var miConfig = new ToolStripMenuItem("打开配置文件 (config.json)");
        miConfig.Click += (s, e) =>
        {
            try { Process.Start("notepad.exe", _configPath); } catch { }
        };

        var miExit = new ToolStripMenuItem("退出 SayWarp");
        miExit.Click += (s, e) => Application.Exit();

        menu.Items.Add(_miStatus);
        menu.Items.Add(_miCode);
        menu.Items.Add(_miIp);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miDirHeader);
        menu.Items.Add(_miModeMacToWin);
        menu.Items.Add(_miModeWinToMac);
        menu.Items.Add(_miModeAuto);
        menu.Items.Add(_miForceMac);
        menu.Items.Add(_miAlwaysShowHud);
        menu.Items.Add(_miMirrorHud);
        menu.Items.Add(_miRequireInput);
        menu.Items.Add(_miPressEnter);
        menu.Items.Add(_miAllowRemoteEnter);
        menu.Items.Add(miDebounceRoot);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_miRestore);
        menu.Items.Add(_miAutoStart);
        menu.Items.Add(miTestMac);
        menu.Items.Add(miReconnect);
        menu.Items.Add(miShowCard);
        menu.Items.Add(miRegen);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miLog);
        menu.Items.Add(miLogFile);
        menu.Items.Add(miConfig);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miExit);

        _trayIcon = new NotifyIcon
        {
            Icon = _iconWaiting,
            Text = "SayWarp - 等待 Mac 连接",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (s, e) => ShowLogWindow();

        RefreshModeMenuState();
        RefreshDebounceChecks();
    }

    private static void RefreshModeMenuState()
    {
        if (_miModeMacToWin == null) return;
        bool canSend = CanWinSend();
        _miModeMacToWin.Checked = (_cfg.mode == ModeMacToWin);
        _miModeWinToMac.Checked = (_cfg.mode == ModeWinToMac);
        _miModeAuto.Checked = (_cfg.mode == ModeAuto);
        _miForceMac.Enabled = canSend;
        _miAlwaysShowHud.Enabled = canSend;
        _miPressEnter.Enabled = canSend;
        if (!canSend)
        {
            _forceMacMode = false;
            _miForceMac.Checked = false;
        }
        RefreshTrayAppearance();
    }

    private static void RefreshDebounceChecks()
    {
        foreach (var kv in _debounceItems)
        {
            kv.Value.Checked = (_cfg.debounceMs == kv.Key);
        }
    }

    private static void ApplyMode(string newMode, bool notifyPeer)
    {
        string normalized = NormalizeMode(newMode);
        bool changed = (_cfg.mode != normalized);
        _cfg.mode = normalized;
        if (changed) SaveConfig();

        if (!CanWinSend())
        {
            _forceMacMode = false;
            LeaveMacFocus();
        }
        RefreshModeMenuState();

        if (changed)
        {
            Log("切换角色模式: " + ModeLabel(normalized));
        }

        if (notifyPeer)
        {
            SendEncryptedToActiveMac(new Dictionary<string, object>
            {
                { "type", "set_mode" },
                { "mode", normalized }
            });
        }
    }

    private static void CopyToClipboardWithTip(string value, string tip)
    {
        try
        {
            Clipboard.SetText(value, TextDataFormat.UnicodeText);
            _trayIcon.ShowBalloonTip(2500, "SayWarp", tip, ToolTipIcon.Info);
        }
        catch { }
    }

    private static void RegeneratePairingCode()
    {
        var r = MessageBox.Show(
            "确定清除当前设备绑定并生成新的随机配对码吗？\n执行后当前连接与旧长期密钥将失效，需要在 Mac 端重新输入新配对码进行配对。",
            "重新配对",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question
        );
        if (r != DialogResult.Yes) return;

        string newCode = SayWarpCryptoWin.GeneratePairingCode();
        byte[] newPairMk = SayWarpCryptoWin.DeriveMasterKeyV3Pair(newCode);
        lock (_configLock)
        {
            _cfg.peers.Clear();
            _cfg.pairingCode = newCode;
            _pairMasterKeyV3 = newPairMk;
            _pairingMode = true;
        }
        SaveConfig();
        ResetAuthBackoff();
        DisconnectActiveSession();

        RefreshTrayAppearance();
        Log("已清除旧设备绑定并开启配对模式（新配对码: " + _cfg.pairingCode + "）", "已清除旧设备绑定并开启配对模式");
        CopyToClipboardWithTip(_cfg.pairingCode, "新配对码 " + _cfg.pairingCode + " 已生成并复制到剪贴板。");
        ShowPairingCard(
            "SayWarp 重新配对引导",
            "已清除旧设备绑定并生成新配对码。请点击复制并粘贴到 Mac 端（绑定成功后本卡片会自动关闭）："
        );
    }

    private static bool IsAutoStartEnabled()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, false))
            {
                return key != null && key.GetValue(RunRegName) != null;
            }
        }
        catch { return false; }
    }

    private static void SetAutoStart(bool enable)
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true))
            {
                if (key == null) return;
                if (enable)
                {
                    string cmd = "\"" + _exePath + "\"";
                    key.SetValue(RunRegName, cmd);
                    Log("已开启 Windows 开机自启");
                }
                else
                {
                    key.DeleteValue(RunRegName, false);
                    Log("已关闭 Windows 开机自启");
                }
            }
        }
        catch (Exception ex)
        {
            Log("设置开机自启失败: " + ex.Message);
        }
    }

    private static Icon TryGetExeIcon()
    {
        try
        {
            if (!string.IsNullOrEmpty(_exePath) && File.Exists(_exePath))
            {
                return Icon.ExtractAssociatedIcon(_exePath);
            }
        }
        catch { }
        return null;
    }

    private static void ShowLogWindow()
    {
        if (_logForm == null || _logForm.IsDisposed)
        {
            _logForm = new Form
            {
                Text = "SayWarp Windows 实时日志 (配对码: " + _cfg.pairingCode + ")",
                Width = 640,
                Height = 360,
                Icon = TryGetExeIcon(),
                StartPosition = FormStartPosition.CenterScreen
            };
            _logBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                Font = new Font("Consolas", 9.5f),
                BackColor = Color.FromArgb(24, 26, 30),
                ForeColor = Color.FromArgb(230, 234, 240)
            };
            _logForm.Controls.Add(_logBox);
            lock (_logLock)
            {
                _logBox.Text = string.Join(Environment.NewLine, _logHistory);
            }
            _logBox.SelectionStart = _logBox.Text.Length;
            _logBox.ScrollToCaret();
        }
        _logForm.Text = "SayWarp Windows 实时日志 (" + (_pairingMode ? ("配对码: " + _cfg.pairingCode) : "已绑定长期密钥") + " | IP: " + GetPrimaryLanIp() + ")";
        _logForm.Show();
        _logForm.WindowState = FormWindowState.Normal;
        _logForm.BringToFront();
    }

    private static void RefreshTrayAppearance()
    {
        if (_trayIcon == null) return;
        string dirLabel = ModeLabel(_cfg.mode);
        bool animating = (_trayAnimTimer != null && _trayAnimTimer.Enabled);
        if (_miCode != null)
        {
            _miCode.Text = _pairingMode
                ? ("配对码: " + _cfg.pairingCode + "  (点击复制)")
                : "设备状态: 已绑定长期密钥（重配点下方）";
        }
        if (_isConnected)
        {
            if (!animating) _trayIcon.Icon = _iconIdle;
            string tip = "SayWarp (" + dirLabel + ") - " + _connectedPeer;
            _trayIcon.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
            _miStatus.Text = "状态: 已加密连接 (" + _connectedPeer + " · " + dirLabel + ")";
        }
        else
        {
            if (!animating) _trayIcon.Icon = _iconWaiting;
            _trayIcon.Text = _pairingMode ? "SayWarp - 等待 Mac 配对" : "SayWarp - 等待已绑定 Mac 连接";
            _miStatus.Text = _pairingMode ? "状态: 等待 Mac 配对..." : "状态: 等待已绑定 Mac 连接...";
        }
        _miIp.Text = "本机 IP: " + GetPrimaryLanIp() + "  (点击复制)";
    }

    private static void ShowPairingCard(string title, string subtitle)
    {
        if (_pairingCardForm == null || _pairingCardForm.IsDisposed)
        {
            _pairingCardForm = new Form
            {
                Text = "SayWarp 配对引导",
                Width = 430,
                Height = 258,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                TopMost = true,
                StartPosition = FormStartPosition.CenterScreen,
                Icon = TryGetExeIcon(),
                BackColor = Color.FromArgb(20, 24, 34),
                ForeColor = Color.FromArgb(236, 242, 248)
            };

            _pairingTitleLabel = new Label
            {
                Left = 22,
                Top = 18,
                Width = 372,
                Height = 26,
                Font = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(74, 242, 197),
                BackColor = Color.Transparent
            };

            _pairingSubLabel = new Label
            {
                Left = 22,
                Top = 48,
                Width = 372,
                Height = 44,
                Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Regular),
                ForeColor = Color.FromArgb(176, 188, 206),
                BackColor = Color.Transparent
            };

            var codePanel = new Panel
            {
                Left = 22,
                Top = 98,
                Width = 370,
                Height = 56,
                BackColor = Color.FromArgb(30, 36, 50)
            };

            _pairingCodeLabel = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Consolas", 21f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.Transparent
            };
            codePanel.Controls.Add(_pairingCodeLabel);

            _pairingIpLabel = new Label
            {
                Left = 22,
                Top = 160,
                Width = 370,
                Height = 20,
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular),
                ForeColor = Color.FromArgb(148, 163, 184),
                BackColor = Color.Transparent
            };

            _pairingCopyBtn = new Button
            {
                Text = "一键复制配对码",
                Left = 22,
                Top = 186,
                Width = 148,
                Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(74, 242, 197),
                ForeColor = Color.FromArgb(16, 20, 28),
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold)
            };
            _pairingCopyBtn.FlatAppearance.BorderSize = 0;
            _pairingCopyBtn.Click += (s, e) =>
            {
                CopyToClipboardWithTip(_cfg.pairingCode, "配对码 " + _cfg.pairingCode + " 已复制，请粘贴到 Mac 端。");
                _pairingCopyBtn.Text = "已复制";
            };

            var regenBtn = new Button
            {
                Text = "更换新配对码",
                Left = 180,
                Top = 186,
                Width = 104,
                Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 48, 66),
                ForeColor = Color.FromArgb(220, 228, 240),
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular)
            };
            regenBtn.FlatAppearance.BorderSize = 0;
            regenBtn.Click += (s, e) =>
            {
                RegeneratePairingCode();
                if (_pairingCodeLabel != null && !_pairingCodeLabel.IsDisposed)
                {
                    _pairingCodeLabel.Text = _cfg.pairingCode;
                    _pairingCopyBtn.Text = "已复制";
                }
            };

            var hideBtn = new Button
            {
                Text = "收起到托盘",
                Left = 294,
                Top = 186,
                Width = 98,
                Height = 30,
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(40, 48, 66),
                ForeColor = Color.FromArgb(220, 228, 240),
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular)
            };
            hideBtn.FlatAppearance.BorderSize = 0;
            hideBtn.Click += (s, e) => _pairingCardForm.Hide();

            _pairingCardForm.FormClosing += (s, e) =>
            {
                if (_running && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    _pairingCardForm.Hide();
                }
            };

            _pairingCardForm.Controls.Add(_pairingTitleLabel);
            _pairingCardForm.Controls.Add(_pairingSubLabel);
            _pairingCardForm.Controls.Add(codePanel);
            _pairingCardForm.Controls.Add(_pairingIpLabel);
            _pairingCardForm.Controls.Add(_pairingCopyBtn);
            _pairingCardForm.Controls.Add(regenBtn);
            _pairingCardForm.Controls.Add(hideBtn);
        }

        _pairingTitleLabel.Text = title;
        _pairingSubLabel.Text = subtitle;
        _pairingCodeLabel.Text = _cfg.pairingCode;
        _pairingIpLabel.Text = "本机局域网 IP: " + GetPrimaryLanIp() + "    TCP 端口: " + _cfg.port;
        _pairingCopyBtn.Text = "一键复制配对码";
        _pairingCardForm.Show();
        _pairingCardForm.WindowState = FormWindowState.Normal;
        _pairingCardForm.BringToFront();
        _pairingCardForm.Activate();
    }

    private static void UpdateTrayStatus(bool connected, string peer)
    {
        if (_uiSync == null) return;
        _uiSync.Post(_ =>
        {
            _isConnected = connected;
            _connectedPeer = peer ?? "";
            if (!connected) LeaveMacFocus();
            if (connected && _pairingCardForm != null && !_pairingCardForm.IsDisposed && _pairingCardForm.Visible)
            {
                _pairingCardForm.Hide();
            }
            RefreshTrayAppearance();
        }, null);
    }

    private static void Log(string message)
    {
        Log(message, message);
    }

    /// 内存/实时日志窗口可显示简短预览；落盘诊断日志自动脱敏，不记录语音正文或配对码
    private static void Log(string uiMessage, string diskMessage)
    {
        DateTime now = DateTime.Now;
        string uiLine = "[" + now.ToString("HH:mm:ss") + "] " + uiMessage;
        string diskLine = "[" + now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + diskMessage;
        if (_consoleMode)
        {
            try { Console.WriteLine(uiLine); } catch { }
        }
        lock (_logLock)
        {
            _logHistory.Add(uiLine);
            if (_logHistory.Count > 300) _logHistory.RemoveAt(0);
            AppendDiskLogLocked(diskLine);
        }
        if (_uiSync != null)
        {
            _uiSync.Post(_ =>
            {
                if (_logBox != null && !_logBox.IsDisposed)
                {
                    _logBox.AppendText((_logBox.TextLength > 0 ? Environment.NewLine : "") + uiLine);
                }
            }, null);
        }
    }

    private static void AppendDiskLogLocked(string diskLine)
    {
        if (string.IsNullOrEmpty(_logPath)) return;
        try
        {
            var fi = new FileInfo(_logPath);
            if (fi.Exists && fi.Length > MaxLogFileBytes)
            {
                string backup = _logPath + ".old";
                try
                {
                    if (File.Exists(backup)) File.Delete(backup);
                    File.Move(_logPath, backup);
                }
                catch { }
            }
            File.AppendAllText(_logPath, diskLine + Environment.NewLine, new UTF8Encoding(false));
        }
        catch { }
    }

    private static string DescribeWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "none";
        string cls = GetWindowClassName(hwnd);
        string proc = "unknown";
        uint pid = 0;
        try
        {
            GetWindowThreadProcessId(hwnd, out pid);
            if (pid != 0)
            {
                using (var p = Process.GetProcessById((int)pid))
                {
                    proc = p.ProcessName;
                }
            }
        }
        catch { }
        return proc + "(pid=" + pid + ",class=" + cls + ")";
    }

    private static string DescribeClipboardHolder()
    {
        try
        {
            IntPtr openWnd = GetOpenClipboardWindow();
            if (openWnd != IntPtr.Zero) return "open=" + DescribeWindow(openWnd);
            IntPtr ownerWnd = GetClipboardOwner();
            if (ownerWnd != IntPtr.Zero) return "owner=" + DescribeWindow(ownerWnd);
        }
        catch { }
        return "none";
    }

    private static bool TrySetClipboardTextWin32(string text, out int win32Err)
    {
        win32Err = 0;
        if (!OpenClipboard(IntPtr.Zero))
        {
            win32Err = Marshal.GetLastWin32Error();
            return false;
        }
        try
        {
            EmptyClipboard();
            int byteLen = (text.Length + 1) * 2;
            IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)byteLen);
            if (hGlobal == IntPtr.Zero)
            {
                win32Err = Marshal.GetLastWin32Error();
                return false;
            }
            IntPtr ptr = GlobalLock(hGlobal);
            if (ptr == IntPtr.Zero)
            {
                win32Err = Marshal.GetLastWin32Error();
                GlobalFree(hGlobal);
                return false;
            }
            try
            {
                char[] chars = text.ToCharArray();
                Marshal.Copy(chars, 0, ptr, chars.Length);
                Marshal.WriteInt16(ptr, chars.Length * 2, 0);
            }
            finally
            {
                GlobalUnlock(hGlobal);
            }
            if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
            {
                win32Err = Marshal.GetLastWin32Error();
                GlobalFree(hGlobal);
                return false;
            }
            return true;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            Log("检测到 Windows 休眠唤醒，正在清理旧连接等待 Mac 自动重连...");
            DisconnectActiveSession();
        }
    }

    private static void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            Log("检测到 Windows 锁屏解锁，正在刷新连接状态...");
            DisconnectActiveSession();
        }
    }

    private static void ShutdownAll()
    {
        _running = false;
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
        try { if (_listener != null) _listener.Stop(); } catch { }
        DisconnectActiveSession();
        if (_trayAnimTimer != null) _trayAnimTimer.Dispose();
        if (_debounceTimer != null) _debounceTimer.Dispose();
        if (_hideHudTimer != null) _hideHudTimer.Dispose();
        if (_mirrorHideTimer != null) _mirrorHideTimer.Dispose();
        if (_catchForm != null && !_catchForm.IsDisposed) _catchForm.Dispose();
        if (_mirrorHudForm != null && !_mirrorHudForm.IsDisposed) _mirrorHudForm.Dispose();
        if (_pairingCardForm != null && !_pairingCardForm.IsDisposed) _pairingCardForm.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        if (_iconWaiting != null) _iconWaiting.Dispose();
        if (_iconIdle != null) _iconIdle.Dispose();
        if (_iconSendFrames != null) { foreach (var ic in _iconSendFrames) ic.Dispose(); }
        if (_iconRecvFrames != null) { foreach (var ic in _iconRecvFrames) ic.Dispose(); }
    }

    private static void DisconnectActiveSession()
    {
        ActiveSession old = null;
        lock (_sessionLock)
        {
            old = _activeSession;
            _activeSession = null;
        }
        if (old != null)
        {
            try { old.Client.Close(); } catch { }
        }
        UpdateTrayStatus(false, "");
    }

    private static List<string> GetLanIPs()
    {
        var ips = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && IsPrivateOrLoopback(ua.Address))
                    {
                        ips.Add(ua.Address.ToString());
                    }
                }
            }
        }
        catch { }
        if (ips.Count == 0) ips.Add("127.0.0.1");
        return ips;
    }

    private static string GetPrimaryLanIp()
    {
        var ips = GetLanIPs();
        foreach (var ip in ips)
        {
            if (ip.StartsWith("192.168.") || ip.StartsWith("10.")) return ip;
        }
        return ips[0];
    }

    private static bool IsPrivateOrLoopback(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        byte[] b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        if (b[0] == 10) return true;
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
        if (b[0] == 192 && b[1] == 168) return true;
        if (b[0] == 169 && b[1] == 254) return true;
        return false;
    }

    private static bool TryAcquirePendingHandshakeSlot()
    {
        lock (_connGuardLock)
        {
            if (_pendingHandshakes >= MaxPendingHandshakes)
            {
                return false;
            }
            _pendingHandshakes++;
            return true;
        }
    }

    private static void ReleasePendingHandshakeSlot()
    {
        lock (_connGuardLock)
        {
            if (_pendingHandshakes > 0)
            {
                _pendingHandshakes--;
            }
        }
    }

    private static bool TryGetAuthBackoffRemainingMs(out int remainingMs)
    {
        lock (_connGuardLock)
        {
            long remainTicks = _authBackoffUntilUtcTicks - DateTime.UtcNow.Ticks;
            if (remainTicks > 0)
            {
                remainingMs = (int)Math.Min((long)int.MaxValue, (remainTicks + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond);
                return true;
            }
            remainingMs = 0;
            return false;
        }
    }

    private static void RecordAuthFailure(out int failCount, out int backoffSeconds)
    {
        lock (_connGuardLock)
        {
            _consecutiveAuthFailures++;
            failCount = _consecutiveAuthFailures;
            int shift = Math.Min(_consecutiveAuthFailures - 1, 5);
            backoffSeconds = Math.Min(MaxAuthBackoffSeconds, 1 << shift);
            long untilTicks = DateTime.UtcNow.AddSeconds(backoffSeconds).Ticks;
            if (untilTicks > _authBackoffUntilUtcTicks)
            {
                _authBackoffUntilUtcTicks = untilTicks;
            }
        }
    }

    private static void ResetAuthBackoff()
    {
        lock (_connGuardLock)
        {
            _consecutiveAuthFailures = 0;
            _authBackoffUntilUtcTicks = 0;
        }
    }

    private static bool ShouldLogGuardThrottle(ref long lastTicks, int intervalMs)
    {
        lock (_connGuardLock)
        {
            long now = DateTime.UtcNow.Ticks;
            if ((now - lastTicks) >= TimeSpan.FromMilliseconds(intervalMs).Ticks)
            {
                lastTicks = now;
                return true;
            }
            return false;
        }
    }

    private static void TcpServerLoop()
    {
        while (_running)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Any, _cfg.port);
                _listener.Start();
                while (_running)
                {
                    TcpClient client = _listener.AcceptTcpClient();
                    var remoteIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                    if (!IsPrivateOrLoopback(remoteIp))
                    {
                        Log("安全拦截非局域网连接: " + remoteIp);
                        client.Close();
                        continue;
                    }
                    int remainMs;
                    if (TryGetAuthBackoffRemainingMs(out remainMs))
                    {
                        if (ShouldLogGuardThrottle(ref _lastBackoffRejectLogTicks, 2000))
                        {
                            int remainSec = (remainMs + 999) / 1000;
                            Log("全局鉴权退避中（剩余 " + remainSec + " 秒），已拒绝新连接: " + remoteIp);
                        }
                        try { client.Close(); } catch { }
                        continue;
                    }
                    if (!TryAcquirePendingHandshakeSlot())
                    {
                        if (ShouldLogGuardThrottle(ref _lastPendingLimitLogTicks, 2000))
                        {
                            Log("未完成握手连接数已达上限 (" + MaxPendingHandshakes + ")，已拒绝新连接: " + remoteIp);
                        }
                        try { client.Close(); } catch { }
                        continue;
                    }
                    try
                    {
                        var t = new Thread(() => HandleClient(client)) { IsBackground = true };
                        t.Start();
                    }
                    catch
                    {
                        ReleasePendingHandshakeSlot();
                        try { client.Close(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running) Log("TCP 监听中断，1.5 秒后自动恢复: " + ex.Message);
            }
            finally
            {
                try { if (_listener != null) _listener.Stop(); } catch { }
            }
            if (_running) Thread.Sleep(1500);
        }
    }

    private static void UdpDiscoveryLoop()
    {
        byte[] reply = Encoding.UTF8.GetBytes("SAYWARP_V3:" + _cfg.port + ":" + _cfg.deviceId);
        while (_running)
        {
            try
            {
                using (var udp = new UdpClient(_cfg.discoveryPort))
                {
                    udp.EnableBroadcast = true;
                    while (_running)
                    {
                        try
                        {
                            IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                            byte[] data = udp.Receive(ref remote);
                            if (!IsPrivateOrLoopback(remote.Address)) continue;
                            string msg = Encoding.UTF8.GetString(data);
                            if (msg.StartsWith("SAYWARP_DISCOVER_V3"))
                            {
                                udp.Send(reply, reply.Length, remote);
                            }
                        }
                        catch (SocketException)
                        {
                            if (!_running) break;
                            throw;
                        }
                        catch { Thread.Sleep(200); }
                    }
                }
            }
            catch (Exception ex)
            {
                if (_running) Log("UDP 发现端口中断，1.5 秒后自动恢复: " + ex.Message);
            }
            if (_running) Thread.Sleep(1500);
        }
    }

    private static string GetWindowClassName(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(128);
            int len = GetClassName(hWnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : "";
        }
        catch { return ""; }
    }

    private static bool IsCurrentCursorIBeam()
    {
        try
        {
            if (_ibeamCursorHandle == IntPtr.Zero)
            {
                _ibeamCursorHandle = LoadCursor(IntPtr.Zero, IDC_IBEAM);
            }
            var ci = new CURSORINFO();
            ci.cbSize = Marshal.SizeOf(typeof(CURSORINFO));
            if (GetCursorInfo(ref ci) && (ci.flags & CURSOR_SHOWING) != 0)
            {
                return ci.hCursor != IntPtr.Zero && ci.hCursor == _ibeamCursorHandle;
            }
        }
        catch { }
        return false;
    }

    /// 精确判断 Windows 当前焦点是否真正处于可编辑文本输入框内
    /// 三层联合判断：Win32 Caret + UIAutomation (Edit / ValuePattern / TextPattern) + 自绘应用 I-Beam 点击兜底
    private static bool IsWindowsTextInputFocused(IntPtr fgHwnd, out string reason)
    {
        reason = "none";
        if (fgHwnd == IntPtr.Zero || fgHwnd == _catchFormHandle || fgHwnd == _mirrorHudHandle)
            return false;

        string fgClass = GetWindowClassName(fgHwnd);
        if (fgClass == "Progman" || fgClass == "WorkerW" || fgClass == "Shell_TrayWnd"
            || fgClass == "Shell_SecondaryTrayWnd" || fgClass == "NotifyIconOverflowWindow")
        {
            reason = "desktop";
            return false;
        }

        // 终端窗口整个视图即为输入区
        if (fgClass == "ConsoleWindowClass" || fgClass == "CASCADIA_HOSTING_WINDOW_CLASS"
            || fgClass == "mintty" || fgClass == "PuTTY" || fgClass == "VirtualConsoleClass")
        {
            reason = "terminal";
            return true;
        }

        // 1. Win32 Caret 检测（记事本、Word、WPS、微信、QQ、资源管理器重命名/地址栏、Qt/WinForms 等）
        try
        {
            uint dummyPid;
            uint fgTid = GetWindowThreadProcessId(fgHwnd, out dummyPid);
            if (fgTid != 0)
            {
                var gui = new GUITHREADINFO();
                gui.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
                if (GetGUIThreadInfo(fgTid, ref gui))
                {
                    if (gui.hwndCaret != IntPtr.Zero || (gui.flags & 0x0001) != 0)
                    {
                        reason = "Win32-Caret";
                        return true;
                    }
                    if (gui.hwndFocus != IntPtr.Zero)
                    {
                        string focusClass = GetWindowClassName(gui.hwndFocus).ToLowerInvariant();
                        if (focusClass.Contains("edit") || focusClass.Contains("scintilla"))
                        {
                            reason = "Win32-EditClass";
                            return true;
                        }
                    }
                }
            }
        }
        catch { }

        // 2. 现代应用 UI Automation 检测（Chrome/Edge/VS Code/Electron/contenteditable/微信/UWP）
        bool uiaExplicitNonInput = false;
        try
        {
            var el = AutomationElement.FocusedElement;
            if (el != null)
            {
                var ct = el.Current.ControlType;
                if (ct == ControlType.Edit)
                {
                    object vpObj;
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out vpObj))
                    {
                        if (!((ValuePattern)vpObj).Current.IsReadOnly)
                        {
                            reason = "UIA-Edit";
                            return true;
                        }
                        uiaExplicitNonInput = true;
                    }
                    else
                    {
                        reason = "UIA-Edit";
                        return true;
                    }
                }
                else if (ct == ControlType.ComboBox)
                {
                    object vpObj;
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out vpObj) && !((ValuePattern)vpObj).Current.IsReadOnly)
                    {
                        reason = "UIA-Combo";
                        return true;
                    }
                    uiaExplicitNonInput = true;
                }
                else if (ct == ControlType.Document || ct == ControlType.Group || ct == ControlType.Custom || ct == ControlType.Pane)
                {
                    object vpObj;
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out vpObj))
                    {
                        if (!((ValuePattern)vpObj).Current.IsReadOnly)
                        {
                            reason = "UIA-Value";
                            return true;
                        }
                    }
                    object tpObj;
                    if (el.TryGetCurrentPattern(TextPattern.Pattern, out tpObj))
                    {
                        try
                        {
                            var tp = (TextPattern)tpObj;
                            object roVal = tp.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute);
                            if (roVal is bool && !(bool)roVal)
                            {
                                reason = "UIA-TextEditable";
                                return true;
                            }
                            if (roVal is bool && (bool)roVal)
                            {
                                uiaExplicitNonInput = true;
                            }
                        }
                        catch { }
                    }
                }
                else if (ct == ControlType.Button || ct == ControlType.ListItem || ct == ControlType.MenuItem
                    || ct == ControlType.TabItem || ct == ControlType.Hyperlink || ct == ControlType.Image
                    || ct == ControlType.CheckBox || ct == ControlType.RadioButton || ct == ControlType.TreeItem)
                {
                    uiaExplicitNonInput = true;
                }
            }
        }
        catch { }

        // 3. 自绘应用（如新版微信/QQ/Electron 未开无障碍树）I-Beam 点击兜底：
        // 若用户刚在该窗口内点击了 I-Beam 输入光标位置，且 UIA 未明确判定为只读/按钮，则视为已进入输入框
        if (!uiaExplicitNonInput && _ibeamFocusedHwnd == fgHwnd)
        {
            reason = "IBeam-Click";
            return true;
        }

        reason = uiaExplicitNonInput ? "UIA-NonInput" : ("NoCaret(" + fgClass + ")");
        return false;
    }

    private static bool IsWindowsTextInputFocused(IntPtr fgHwnd)
    {
        string ignored;
        return IsWindowsTextInputFocused(fgHwnd, out ignored);
    }

    private static void FocusMonitorLoop()
    {
        POINT lastPt;
        GetCursorPos(out lastPt);
        IntPtr lastFg = GetForegroundWindow();
        long lastMoveTick = 0;
        long lastSentTick = 0;
        long lastInputCheckTick = 0;
        long checkBoostUntilTick = 0;
        int recentMoves = 0;
        bool prevLButtonDown = false;
        bool pressedOnIBeam = false;
        bool lastInputActiveSent = false;

        while (_running)
        {
            Thread.Sleep(25);
            long now = DateTime.UtcNow.Ticks;
            if (now < Interlocked.Read(ref _ignoreInputUntilTicks))
            {
                GetCursorPos(out lastPt);
                lastFg = GetForegroundWindow();
                recentMoves = 0;
                continue;
            }

            POINT curPt;
            GetCursorPos(out curPt);
            IntPtr curFg = GetForegroundWindow();
            int dx = Math.Abs(curPt.X - lastPt.X);
            int dy = Math.Abs(curPt.Y - lastPt.Y);
            bool fgChanged = (curFg != IntPtr.Zero && curFg != lastFg && curFg != _catchFormHandle && curFg != _mirrorHudHandle);
            if (fgChanged && curFg != _ibeamFocusedHwnd)
            {
                _ibeamFocusedHwnd = IntPtr.Zero;
            }

            bool lButtonDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
            bool lButtonPressed = (!prevLButtonDown && lButtonDown);
            bool lButtonReleased = (prevLButtonDown && !lButtonDown);
            if (lButtonPressed)
            {
                pressedOnIBeam = IsCurrentCursorIBeam();
            }
            if (lButtonReleased)
            {
                bool ibeamNow = pressedOnIBeam || IsCurrentCursorIBeam();
                _ibeamFocusedHwnd = ibeamNow ? curFg : IntPtr.Zero;
                pressedOnIBeam = false;
            }
            prevLButtonDown = lButtonDown;
            lastPt = curPt;
            lastFg = curFg;

            bool triggered = false;
            if (dx >= 2 || dy >= 2)
            {
                if ((now - lastMoveTick) <= TimeSpan.FromMilliseconds(400).Ticks) recentMoves++;
                else recentMoves = 1;
                lastMoveTick = now;
                if (recentMoves >= 2) triggered = true;
            }
            if (fgChanged || lButtonReleased) triggered = true;

            if (triggered)
            {
                Interlocked.Exchange(ref _lastWinActivityTicks, now);
                // 点击/切窗/移动后持续高频检测 1.5 秒，确保 Chrome/微信/Electron 延迟 50~150ms 切换焦点也能立刻捕获
                checkBoostUntilTick = now + TimeSpan.FromMilliseconds(1500).Ticks;

                // 若 Windows 允许发送（win_to_mac 或 auto），用户回到 Windows 时释放隐形发件舱
                if (CanWinSend() && _uiSync != null)
                {
                    _uiSync.Post(_ => LeaveMacFocus(), null);
                }
            }

            if (!_cfg.requireInputFocus)
            {
                if (triggered && (now - lastSentTick) >= TimeSpan.FromMilliseconds(220).Ticks)
                {
                    lastSentTick = now;
                    lastInputActiveSent = true;
                    SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "win_active" } });
                }
                continue;
            }

            bool inBoostWindow = (now <= checkBoostUntilTick);
            bool shouldCheck = fgChanged || lButtonReleased
                || ((inBoostWindow || lastInputActiveSent) && (now - lastInputCheckTick) >= TimeSpan.FromMilliseconds(60).Ticks);

            if (shouldCheck && _activeSession != null)
            {
                lastInputCheckTick = now;
                string reason;
                bool inInput = IsWindowsTextInputFocused(curFg, out reason);
                if (inInput)
                {
                    bool becameFocused = !lastInputActiveSent;
                    if (becameFocused || (triggered && (now - lastSentTick) >= TimeSpan.FromMilliseconds(260).Ticks))
                    {
                        lastInputActiveSent = true;
                        lastSentTick = now;
                        if (becameFocused) Log("输入框焦点: 进入 (" + reason + ")");
                        SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "win_active" } });
                    }
                }
                else if (lastInputActiveSent)
                {
                    lastInputActiveSent = false;
                    lastSentTick = now;
                    Log("输入框焦点: 离开 (" + reason + ")");
                    SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "win_blur" } });
                }
            }
        }
    }

    private static bool SendEncryptedToActiveMac(Dictionary<string, object> payload)
    {
        var ser = new JavaScriptSerializer();
        ActiveSession dead = null;
        lock (_sessionLock)
        {
            if (_activeSession == null) return false;
            try
            {
                byte[] plain = Encoding.UTF8.GetBytes(ser.Serialize(payload));
                var sealedEnv = _activeSession.Crypto.Seal(plain, SayWarpCryptoWin.DirWinToMac);
                _activeSession.Writer.WriteLine(ser.Serialize(sealedEnv));
                _activeSession.Writer.Flush();
                return true;
            }
            catch
            {
                dead = _activeSession;
                _activeSession = null;
            }
        }
        if (dead != null)
        {
            try { dead.Client.Close(); } catch { }
            UpdateTrayStatus(false, "");
        }
        return false;
    }

    private static void HandleClient(TcpClient client)
    {
        string peerIp = "unknown";
        var ser = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        ActiveSession mySession = null;
        bool holdingPendingSlot = true;

        try
        {
            using (client)
            {
                peerIp = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
                client.NoDelay = true;
                client.ReceiveTimeout = HandshakeTimeoutMs;
                client.SendTimeout = HandshakeTimeoutMs;
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
            {
                // 1. 发送 16 字节随机挑战 (v3)
                string myDeviceId;
                bool isPairingSnapshot;
                byte[] pairMkSnapshot;
                lock (_configLock)
                {
                    myDeviceId = _cfg.deviceId;
                    isPairingSnapshot = _pairingMode;
                    pairMkSnapshot = _pairMasterKeyV3;
                }
                string myDeviceName = LocalDeviceName();
                byte[] serverNonce = SayWarpCryptoWin.RandomBytes(16);
                writer.WriteLine(ser.Serialize(new Dictionary<string, object>
                {
                    { "type", "challenge" },
                    { "v", 3 },
                    { "nonce", Convert.ToBase64String(serverNonce) },
                    { "server_id", myDeviceId },
                    { "device_name", myDeviceName },
                    { "pairing", isPairingSnapshot }
                }));

                // 2. 读取客户端挑战响应
                string authLine = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(authLine)) return;
                var authMsg = ser.Deserialize<Dictionary<string, object>>(authLine);
                if (authMsg == null || !authMsg.ContainsKey("type") || authMsg["type"] == null || authMsg["type"].ToString() != "auth")
                {
                    int failCount;
                    int delaySec;
                    RecordAuthFailure(out failCount, out delaySec);
                    Log("握手格式错误，已拒绝: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                    writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"握手格式错误\"}");
                    return;
                }

                int clientVer = 0;
                if (authMsg.ContainsKey("v") && authMsg["v"] != null)
                {
                    try { clientVer = Convert.ToInt32(authMsg["v"]); } catch { clientVer = 0; }
                }
                if (clientVer != 3)
                {
                    Log("拒绝旧版本协议客户端 (v" + clientVer + "): " + peerIp);
                    writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"请把 Mac 端升级到 v0.1.3\"}");
                    return;
                }

                if (!authMsg.ContainsKey("mode") || authMsg["mode"] == null
                    || !authMsg.ContainsKey("client_id") || authMsg["client_id"] == null
                    || !authMsg.ContainsKey("client_nonce") || authMsg["client_nonce"] == null
                    || !authMsg.ContainsKey("proof") || authMsg["proof"] == null)
                {
                    int failCount;
                    int delaySec;
                    RecordAuthFailure(out failCount, out delaySec);
                    Log("握手字段缺失，已拒绝: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                    writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"握手格式错误\"}");
                    return;
                }

                string authMode = authMsg["mode"].ToString();
                string clientId = authMsg["client_id"].ToString().Trim();
                string clientName = authMsg.ContainsKey("device_name") && authMsg["device_name"] != null
                    ? authMsg["device_name"].ToString().Trim()
                    : "";
                byte[] clientNonce = Convert.FromBase64String(authMsg["client_nonce"].ToString());
                byte[] clientProof = Convert.FromBase64String(authMsg["proof"].ToString());
                if (string.IsNullOrEmpty(clientId) || clientNonce.Length != 16 || clientProof.Length != 32)
                {
                    int failCount;
                    int delaySec;
                    RecordAuthFailure(out failCount, out delaySec);
                    Log("握手参数无效，已拒绝: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                    writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"握手参数无效\"}");
                    return;
                }

                int remainMs;
                if (TryGetAuthBackoffRemainingMs(out remainMs))
                {
                    int remainSec = (remainMs + 999) / 1000;
                    Log("全局鉴权退避中（剩余 " + remainSec + " 秒），已拒绝握手: " + peerIp);
                    writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"鉴权尝试过于频繁，请稍后再试\"}");
                    return;
                }

                SayWarpCryptoWin crypto = null;
                byte[] expectedClientProof = null;
                byte[] serverProof = null;

                if (authMode == "pair")
                {
                    if (!_pairingMode || pairMkSnapshot == null)
                    {
                        int failCount;
                        int delaySec;
                        RecordAuthFailure(out failCount, out delaySec);
                        Log("拒绝未授权配对请求（当前已绑定其他设备）: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                        writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"Windows 已绑定其他设备，请在 Windows 托盘点重新配对\"}");
                        return;
                    }

                    SayWarpCryptoWin.DeriveSessionV3(pairMkSnapshot, serverNonce, clientNonce, out crypto, out expectedClientProof, out serverProof);
                    if (!SayWarpCryptoWin.ConstantTimeEqual(clientProof, expectedClientProof))
                    {
                        int failCount;
                        int delaySec;
                        RecordAuthFailure(out failCount, out delaySec);
                        Log("配对码校验失败，已拒绝: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                        long nowTicks = DateTime.UtcNow.Ticks;
                        long prevTicks = Interlocked.Read(ref _lastAuthFailPromptTicks);
                        if ((nowTicks - prevTicks) >= TimeSpan.FromSeconds(30).Ticks &&
                            Interlocked.CompareExchange(ref _lastAuthFailPromptTicks, nowTicks, prevTicks) == prevTicks &&
                            _uiSync != null && !_consoleMode)
                        {
                            string rejectedIp = peerIp;
                            _uiSync.Post(_ =>
                            {
                                ShowPairingCard(
                                    "检测到 Mac 配对码不匹配",
                                    "Mac (" + rejectedIp + ") 使用了旧配对码尝试连接。请点击下方复制当前最新配对码并粘贴到 Mac 端："
                                );
                            }, null);
                        }
                        writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"配对码不正确\"}");
                        return;
                    }

                    // 3a. 配对鉴权通过：清零退避并下发 256 位随机长期密钥完成绑定确认
                    ResetAuthBackoff();
                    writer.WriteLine(ser.Serialize(new Dictionary<string, object>
                    {
                        { "type", "auth_ok" },
                        { "proof", Convert.ToBase64String(serverProof) }
                    }));

                    byte[] ltk = SayWarpCryptoWin.RandomBytes(32);
                    var bindPayload = new Dictionary<string, object>
                    {
                        { "type", "pair_bind" },
                        { "ltk", Convert.ToBase64String(ltk) },
                        { "server_id", myDeviceId },
                        { "device_name", myDeviceName }
                    };
                    byte[] bindPlain = Encoding.UTF8.GetBytes(ser.Serialize(bindPayload));
                    var bindEnv = crypto.Seal(bindPlain, SayWarpCryptoWin.DirWinToMac);
                    writer.WriteLine(ser.Serialize(bindEnv));

                    string ackLine = reader.ReadLine();
                    if (string.IsNullOrWhiteSpace(ackLine)) return;
                    var ackEnv = ser.Deserialize<Dictionary<string, object>>(ackLine);
                    byte[] ackPlain = crypto.Open(ackEnv, SayWarpCryptoWin.DirMacToWin);
                    var ackMsg = ser.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(ackPlain));
                    if (ackMsg == null || !ackMsg.ContainsKey("type") || ackMsg["type"] == null
                        || ackMsg["type"].ToString() != "pair_bind_ack"
                        || !ackMsg.ContainsKey("client_id") || ackMsg["client_id"] == null
                        || ackMsg["client_id"].ToString().Trim() != clientId)
                    {
                        Log("配对绑定确认失败，已中止: " + peerIp);
                        return;
                    }

                    string ackName = ackMsg.ContainsKey("device_name") && ackMsg["device_name"] != null
                        ? ackMsg["device_name"].ToString().Trim()
                        : clientName;
                    string protectedLtk = ProtectLtk(ltk);
                    if (string.IsNullOrEmpty(protectedLtk))
                    {
                        Log("DPAPI 加密长期密钥失败，配对中止");
                        return;
                    }

                    bool saved = false;
                    lock (_configLock)
                    {
                        if (!_pairingMode)
                        {
                            Log("配对状态已被并发修改，中止绑定: " + peerIp);
                            return;
                        }
                        var prevPeers = new List<PeerBinding>(_cfg.peers);
                        _cfg.peers.Clear();
                        _cfg.peers.Add(new PeerBinding
                        {
                            deviceId = clientId,
                            deviceName = ackName,
                            ltkProtected = protectedLtk
                        });
                        if (SaveConfig())
                        {
                            _pairingMode = false;
                            saved = true;
                        }
                        else
                        {
                            _cfg.peers = prevPeers;
                        }
                    }
                    if (!saved)
                    {
                        Log("保存绑定配置失败，未退出配对模式，配对中止: " + peerIp);
                        return;
                    }

                    var donePayload = new Dictionary<string, object>
                    {
                        { "type", "pair_done" },
                        { "server_id", myDeviceId }
                    };
                    byte[] donePlain = Encoding.UTF8.GetBytes(ser.Serialize(donePayload));
                    var doneEnv = crypto.Seal(donePlain, SayWarpCryptoWin.DirWinToMac);
                    writer.WriteLine(ser.Serialize(doneEnv));

                    if (_uiSync != null)
                    {
                        _uiSync.Post(_ =>
                        {
                            if (_pairingCardForm != null && !_pairingCardForm.IsDisposed && _pairingCardForm.Visible)
                            {
                                _pairingCardForm.Hide();
                            }
                            RefreshTrayAppearance();
                        }, null);
                    }
                    string boundDisplay = string.IsNullOrEmpty(ackName) ? peerIp : (ackName + " / " + peerIp);
                    Log("已完成设备配对并绑定长期密钥: " + boundDisplay);
                    return;
                }
                else if (authMode == "bind")
                {
                    byte[] boundLtk = null;
                    lock (_configLock)
                    {
                        for (int i = 0; i < _cfg.peers.Count; i++)
                        {
                            if (_cfg.peers[i].deviceId == clientId)
                            {
                                boundLtk = UnprotectLtk(_cfg.peers[i].ltkProtected);
                                break;
                            }
                        }
                    }

                    if (boundLtk == null)
                    {
                        int failCount;
                        int delaySec;
                        RecordAuthFailure(out failCount, out delaySec);
                        Log("拒绝未绑定设备的连接尝试: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                        writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"Windows 未绑定此设备或已重新配对，请在 Mac 端输入新配对码\"}");
                        return;
                    }

                    SayWarpCryptoWin.DeriveSessionV3(boundLtk, serverNonce, clientNonce, out crypto, out expectedClientProof, out serverProof);
                    if (!SayWarpCryptoWin.ConstantTimeEqual(clientProof, expectedClientProof))
                    {
                        int failCount;
                        int delaySec;
                        RecordAuthFailure(out failCount, out delaySec);
                        Log("长期密钥校验失败，已拒绝: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                        writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"设备长期密钥校验失败，请重新配对\"}");
                        return;
                    }

                    if (!string.IsNullOrEmpty(clientName))
                    {
                        bool nameChanged = false;
                        lock (_configLock)
                        {
                            for (int i = 0; i < _cfg.peers.Count; i++)
                            {
                                if (_cfg.peers[i].deviceId == clientId && _cfg.peers[i].deviceName != clientName)
                                {
                                    _cfg.peers[i].deviceName = clientName;
                                    nameChanged = true;
                                    break;
                                }
                            }
                        }
                        if (nameChanged) SaveConfig();
                    }

                    // 3b. 绑定握手通过，清零退避并返回服务端证明
                    ResetAuthBackoff();
                    writer.WriteLine(ser.Serialize(new Dictionary<string, object>
                    {
                        { "type", "auth_ok" },
                        { "proof", Convert.ToBase64String(serverProof) }
                    }));
                }
                else
                {
                    int failCount;
                    int delaySec;
                    RecordAuthFailure(out failCount, out delaySec);
                    Log("不支持的握手模式，已拒绝: " + peerIp + "（连续失败 " + failCount + " 次，全局退避 " + delaySec + " 秒）");
                    writer.WriteLine("{\"type\":\"auth_fail\",\"message\":\"不支持的握手模式\"}");
                    return;
                }

                if (holdingPendingSlot)
                {
                    ReleasePendingHandshakeSlot();
                    holdingPendingSlot = false;
                }

                // 25 秒读超时 + 3 秒写超时：配合 Mac 端 6 秒空闲心跳，彻底杜绝息屏休眠后的半开僵尸连接
                client.ReceiveTimeout = 25000;
                client.SendTimeout = 3000;
                mySession = new ActiveSession { Client = client, Writer = writer, Crypto = crypto, Peer = peerIp };
                ActiveSession prevSession = null;
                lock (_sessionLock)
                {
                    prevSession = _activeSession;
                    _activeSession = mySession;
                }
                if (prevSession != null)
                {
                    try { prevSession.Client.Close(); } catch { }
                }
                UpdateTrayStatus(true, peerIp);
                Log("Mac 已通过加密鉴权连接: " + peerIp);

                // 4. 加密帧循环
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var env = ser.Deserialize<Dictionary<string, object>>(line);
                    byte[] plainBytes = crypto.Open(env, SayWarpCryptoWin.DirMacToWin);
                    var msg = ser.Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(plainBytes));
                    if (msg == null || !msg.ContainsKey("type") || msg["type"] == null) continue;

                    string type = msg["type"].ToString();
                    if (type == "hello")
                    {
                        if (msg.ContainsKey("mode") && msg["mode"] != null && _uiSync != null)
                        {
                            string peerMode = msg["mode"].ToString();
                            _uiSync.Post(_ => ApplyMode(peerMode, false), null);
                        }
                        SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "hello_ack" }, { "ok", true } });
                        long lastWin = Interlocked.Read(ref _lastWinActivityTicks);
                        if (lastWin > 0 && (DateTime.UtcNow.Ticks - lastWin) <= TimeSpan.FromSeconds(3).Ticks)
                        {
                            if (!_cfg.requireInputFocus || IsWindowsTextInputFocused(GetForegroundWindow()))
                            {
                                SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "win_active" } });
                            }
                            else
                            {
                                SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "win_blur" } });
                            }
                        }
                    }
                    else if (type == "ping")
                    {
                        SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "pong" } });
                    }
                    else if (type == "set_mode")
                    {
                        if (msg.ContainsKey("mode") && msg["mode"] != null && _uiSync != null)
                        {
                            string nextMode = msg["mode"].ToString();
                            _uiSync.Post(_ => ApplyMode(nextMode, false), null);
                        }
                    }
                    else if (type == "mac_active")
                    {
                        if (CanWinSend() && _uiSync != null)
                        {
                            _uiSync.Post(_ => ActivateCatchFormForMacFocus(), null);
                        }
                    }
                    else if (type == "paste_ack")
                    {
                        bool ackOk = msg.ContainsKey("ok") && msg["ok"] is bool && (bool)msg["ok"];
                        string ackMsg = msg.ContainsKey("message") && msg["message"] != null ? msg["message"].ToString() : "";
                        if (_uiSync != null)
                        {
                            _uiSync.Post(_ => ShowCatchResult(ackOk, ackMsg), null);
                        }
                    }
                    else if (type == "preview")
                    {
                        string pText = msg.ContainsKey("text") && msg["text"] != null ? msg["text"].ToString() : "";
                        string pPhase = msg.ContainsKey("phase") && msg["phase"] != null ? msg["phase"].ToString() : "listening";
                        if (_uiSync != null)
                        {
                            _uiSync.Post(_ =>
                            {
                                if (pPhase == "clear" || string.IsNullOrEmpty(pText))
                                {
                                    HideMirrorHud();
                                }
                                else
                                {
                                    string badge = (pPhase == "ready") ? "传送中..." : "听写中...";
                                    StartTrayAnimation(false, 1600);
                                    ShowMirrorHud(pText, badge, Color.FromArgb(56, 224, 255), 6000);
                                }
                            }, null);
                        }
                    }
                    else if (type == "paste")
                    {
                        string text = msg.ContainsKey("text") && msg["text"] != null ? msg["text"].ToString() : "";
                        bool enter = msg.ContainsKey("enter") && msg["enter"] is bool && (bool)msg["enter"];
                        bool effectiveEnter = enter && _cfg.allowRemoteEnter;
                        if (string.IsNullOrEmpty(text))
                        {
                            SendEncryptedToActiveMac(new Dictionary<string, object> { { "type", "paste_ack" }, { "ok", true }, { "message", "empty" } });
                            continue;
                        }

                        var preview = text.Length > 36 ? text.Substring(0, 36) + "..." : text;
                        Log(
                            "收到加密语音文本 (" + text.Length + "字): " + preview.Replace("\r", " ").Replace("\n", " "),
                            "收到加密语音文本 (" + text.Length + "字)"
                        );
                        if (_uiSync != null)
                        {
                            _uiSync.Post(_ => StartTrayAnimation(false, 1100), null);
                        }

                        var wait = new ManualResetEventSlim(false);
                        bool ok = false;
                        string err = "";
                        _pasteQueue.Add(new PasteJob
                        {
                            Text = text,
                            PressEnter = effectiveEnter,
                            Done = (success, message) => { ok = success; err = message; wait.Set(); }
                        });
                        bool completed = wait.Wait(5000);
                        if (!completed)
                        {
                            ok = false;
                            err = "粘贴超时(" + _pasteStage + ")";
                        }
                        if (!ok)
                        {
                            Log("[上屏失败] 原因=" + err + " | 前台=" + DescribeWindow(GetForegroundWindow()) + " | 剪贴板=" + DescribeClipboardHolder() + " | 字数=" + text.Length);
                        }

                        if (_uiSync != null)
                        {
                            string finalText = text;
                            bool finalOk = ok;
                            string finalErr = err;
                            _uiSync.Post(_ =>
                            {
                                if (finalOk)
                                {
                                    ShowMirrorHud(finalText, "已上屏", Color.FromArgb(74, 242, 197), 1300);
                                }
                                else
                                {
                                    ShowMirrorHud(string.IsNullOrEmpty(finalErr) ? finalText : finalErr, "上屏失败", Color.FromArgb(239, 68, 68), 2500);
                                }
                            }, null);
                        }

                        SendEncryptedToActiveMac(new Dictionary<string, object>
                        {
                            { "type", "paste_ack" },
                            { "ok", ok },
                            { "message", err }
                        });
                    }
                }
            }
            }
        }
        catch (Exception ex)
        {
            if (_running) Log("连接断开 (" + peerIp + "): " + ex.Message);
        }
        finally
        {
            if (holdingPendingSlot)
            {
                ReleasePendingHandshakeSlot();
                holdingPendingSlot = false;
            }
            bool cleared = false;
            lock (_sessionLock)
            {
                if (mySession != null && object.ReferenceEquals(_activeSession, mySession))
                {
                    _activeSession = null;
                    cleared = true;
                }
            }
            if (cleared) UpdateTrayStatus(false, "");
        }
    }

    private static void PasteWorkerLoop()
    {
        foreach (var job in _pasteQueue.GetConsumingEnumerable())
        {
            try
            {
                Interlocked.Exchange(ref _ignoreInputUntilTicks, DateTime.UtcNow.AddMilliseconds(500).Ticks);

                _pasteStage = "backup_clipboard";
                string savedText = null;
                bool hadText = false;
                if (_cfg.restoreClipboard)
                {
                    try
                    {
                        if (Clipboard.ContainsText(TextDataFormat.UnicodeText))
                        {
                            savedText = Clipboard.GetText(TextDataFormat.UnicodeText);
                            hadText = true;
                        }
                    }
                    catch { }
                }

                _pasteStage = "set_clipboard";
                bool setOk = false;
                int attempts = 0;
                string clipMethod = "ole";
                string lastClipErr = "";
                for (int i = 0; i < 10; i++)
                {
                    attempts++;
                    try
                    {
                        Clipboard.SetText(job.Text, TextDataFormat.UnicodeText);
                        setOk = true;
                        break;
                    }
                    catch (Exception cex)
                    {
                        lastClipErr = cex.GetType().Name + ":" + cex.Message;
                        Thread.Sleep(30);
                    }
                }
                if (!setOk)
                {
                    clipMethod = "win32";
                    for (int i = 0; i < 5; i++)
                    {
                        attempts++;
                        int wErr;
                        if (TrySetClipboardTextWin32(job.Text, out wErr))
                        {
                            setOk = true;
                            break;
                        }
                        lastClipErr = "Win32OpenClipboard(" + wErr + ")";
                        Thread.Sleep(30);
                    }
                }

                if (!setOk)
                {
                    Log("[粘贴诊断] 剪贴板写入重试 " + attempts + " 次均失败: " + lastClipErr + " | 占用=" + DescribeClipboardHolder());
                    _pasteStage = "idle";
                    job.Done(false, "剪贴板被占用");
                    continue;
                }
                if (attempts > 1)
                {
                    Log("[粘贴诊断] 剪贴板重试成功 (尝试=" + attempts + ", 方式=" + clipMethod + ")");
                }

                _pasteStage = "send_input";
                Thread.Sleep(30);
                IntPtr fgBefore = GetForegroundWindow();
                uint sent = SendCtrlV(job.PressEnter);
                if (sent == 0)
                {
                    int code = Marshal.GetLastWin32Error();
                    string hint = (code == 5) ? "，目标窗口可能是管理员权限(UIPI)" : "";
                    Log("[粘贴诊断] SendInput 返回 0 (err=" + code + hint + ") | 前台=" + DescribeWindow(fgBefore));
                    job.Done(false, "SendInput 被拦截(" + code + ")");
                }
                else
                {
                    job.Done(true, "ok");
                }

                _pasteStage = "restore_clipboard";
                if (_cfg.restoreClipboard && hadText && savedText != null && savedText != job.Text)
                {
                    Thread.Sleep(220);
                    try
                    {
                        if (Clipboard.ContainsText(TextDataFormat.UnicodeText) &&
                            Clipboard.GetText(TextDataFormat.UnicodeText) == job.Text)
                        {
                            Clipboard.SetText(savedText, TextDataFormat.UnicodeText);
                        }
                    }
                    catch { }
                }
                _pasteStage = "idle";
            }
            catch (Exception ex)
            {
                _pasteStage = "idle";
                Log("[粘贴诊断] PasteWorker 异常: " + ex.GetType().Name + ": " + ex.Message);
                job.Done(false, ex.Message);
            }
        }
    }

    private static uint SendCtrlV(bool pressEnter)
    {
        var inputs = new List<INPUT>
        {
            MakeKey(VK_CONTROL, false),
            MakeKey(VK_V, false),
            MakeKey(VK_V, true),
            MakeKey(VK_CONTROL, true)
        };
        if (pressEnter)
        {
            inputs.Add(MakeKey(VK_RETURN, false));
            inputs.Add(MakeKey(VK_RETURN, true));
        }
        return SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
    }

    private static INPUT MakeKey(ushort vk, bool keyUp)
    {
        ushort scan = (ushort)MapVirtualKeyW(vk, 0);
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = scan,
                    dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }
}

internal static class SayWarpSelfTestRunner
{
    private static int _total;
    private static int _passed;

    public static int Run(string vectorPath)
    {
        _total = 0;
        _passed = 0;

        if (string.IsNullOrEmpty(vectorPath))
        {
            Console.Error.WriteLine("Usage: SayWarp.exe --selftest <path-to-test-vectors.json>");
            return 1;
        }

        if (!File.Exists(vectorPath))
        {
            Console.Error.WriteLine("[FAIL] Test vectors file not found: " + vectorPath);
            return 1;
        }

        Dictionary<string, object> v2;
        Dictionary<string, object> v3;
        try
        {
            string rawJson = File.ReadAllText(vectorPath, Encoding.UTF8);
            var serializer = new JavaScriptSerializer();
            object parsed = serializer.DeserializeObject(rawJson);
            var root = parsed as Dictionary<string, object>;
            if (root == null || !root.ContainsKey("v2") || !root.ContainsKey("v3"))
            {
                Console.Error.WriteLine("[FAIL] Missing top-level 'v2' or 'v3' object in: " + vectorPath);
                return 1;
            }
            v2 = root["v2"] as Dictionary<string, object>;
            v3 = root["v3"] as Dictionary<string, object>;
            if (v2 == null || v3 == null)
            {
                Console.Error.WriteLine("[FAIL] Invalid 'v2' or 'v3' section in: " + vectorPath);
                return 1;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[FAIL] Failed to parse JSON: " + ex.Message);
            return 1;
        }

        RunNormalizeCodeTests(GetList(v2, "normalize_code"));
        RunMasterKeyTests("v2/master_key", GetList(v2, "master_key"), false);
        RunSessionDeriveTests("v2/session_derive", GetList(v2, "session_derive"), false);
        RunFrameTests("v2/frames", GetList(v2, "frames"));
        RunFrameRejectTests("v2/frame_rejects", GetList(v2, "frame_rejects"));

        RunMasterKeyTests("v3/pair_master_key", GetList(v3, "pair_master_key"), true);
        RunSessionDeriveTests("v3/session_derive", GetList(v3, "session_derive"), true);
        RunFrameTests("v3/frames", GetList(v3, "frames"));
        RunFrameRejectTests("v3/frame_rejects", GetList(v3, "frame_rejects"));

        Console.WriteLine("Summary: " + _passed + "/" + _total + " passed");
        return (_total > 0 && _passed == _total) ? 0 : 1;
    }

    private static void Record(string label, bool passed, string detail)
    {
        _total++;
        if (passed)
        {
            _passed++;
            Console.WriteLine("[PASS] " + label);
        }
        else
        {
            string suffix = string.IsNullOrEmpty(detail) ? "" : (" - " + detail);
            Console.WriteLine("[FAIL] " + label + suffix);
        }
    }

    private static System.Collections.IList GetList(Dictionary<string, object> dict, string key)
    {
        if (dict == null || !dict.ContainsKey(key)) return null;
        return dict[key] as System.Collections.IList;
    }

    private static string GetString(Dictionary<string, object> dict, string key)
    {
        if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
        return dict[key] as string;
    }

    private static void RunNormalizeCodeTests(System.Collections.IList items)
    {
        if (items == null || items.Count == 0)
        {
            Record("v2/normalize_code", false, "missing or empty section");
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i] as Dictionary<string, object>;
            string name = GetString(item, "name") ?? "(unnamed)";
            string label = "v2/normalize_code/" + name;
            string input = GetString(item, "input");
            string expected = GetString(item, "expected");
            if (input == null || expected == null)
            {
                Record(label, false, "missing fields");
                continue;
            }
            string actual = SayWarpCryptoWin.NormalizeCode(input);
            if (actual == expected)
            {
                Record(label, true, null);
            }
            else
            {
                Record(label, false, "expected '" + expected + "', got '" + actual + "'");
            }
        }
    }

    private static void RunMasterKeyTests(string prefix, System.Collections.IList items, bool isV3Pair)
    {
        if (items == null || items.Count == 0)
        {
            Record(prefix, false, "missing or empty section");
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i] as Dictionary<string, object>;
            string name = GetString(item, "name") ?? "(unnamed)";
            string label = prefix + "/" + name;
            string code = GetString(item, "pairing_code");
            string expectedB64 = GetString(item, "expected_master_key_b64");
            if (code == null || expectedB64 == null)
            {
                Record(label, false, "missing fields");
                continue;
            }
            byte[] actual = isV3Pair
                ? SayWarpCryptoWin.DeriveMasterKeyV3Pair(code)
                : SayWarpCryptoWin.DeriveMasterKey(code);
            string actualB64 = Convert.ToBase64String(actual);
            if (actualB64 == expectedB64)
            {
                Record(label, true, null);
            }
            else
            {
                Record(label, false, "expected " + expectedB64 + ", got " + actualB64);
            }
        }
    }

    private static void RunSessionDeriveTests(string prefix, System.Collections.IList items, bool isV3)
    {
        if (items == null || items.Count == 0)
        {
            Record(prefix, false, "missing or empty section");
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i] as Dictionary<string, object>;
            string name = GetString(item, "name") ?? "(unnamed)";
            string label = prefix + "/" + name;
            try
            {
                string mkB64 = GetString(item, "master_key_b64");
                string snB64 = GetString(item, "server_nonce_b64");
                string cnB64 = GetString(item, "client_nonce_b64");
                string expSeed = GetString(item, "expected_seed_b64");
                string expEnc = GetString(item, "expected_enc_key_b64");
                string expMac = GetString(item, "expected_mac_key_b64");
                string expClientProof = GetString(item, "expected_client_proof_b64");
                string expServerProof = GetString(item, "expected_server_proof_b64");

                if (mkB64 == null || snB64 == null || cnB64 == null ||
                    expSeed == null || expEnc == null || expMac == null ||
                    expClientProof == null || expServerProof == null)
                {
                    Record(label, false, "missing fields");
                    continue;
                }

                byte[] mk = Convert.FromBase64String(mkB64);
                byte[] sn = Convert.FromBase64String(snB64);
                byte[] cn = Convert.FromBase64String(cnB64);

                SayWarpCryptoWin crypto;
                byte[] seed;
                byte[] encKey;
                byte[] macKey;
                byte[] clientProof;
                byte[] serverProof;
                if (isV3)
                {
                    SayWarpCryptoWin.DeriveSessionDetailsV3(
                        mk, sn, cn,
                        out crypto, out seed, out encKey, out macKey,
                        out clientProof, out serverProof);
                }
                else
                {
                    SayWarpCryptoWin.DeriveSessionDetails(
                        mk, sn, cn,
                        out crypto, out seed, out encKey, out macKey,
                        out clientProof, out serverProof);
                }

                var mismatches = new List<string>();
                if (Convert.ToBase64String(seed) != expSeed) mismatches.Add("seed");
                if (Convert.ToBase64String(encKey) != expEnc) mismatches.Add("encKey");
                if (Convert.ToBase64String(macKey) != expMac) mismatches.Add("macKey");
                if (Convert.ToBase64String(clientProof) != expClientProof) mismatches.Add("clientProof");
                if (Convert.ToBase64String(serverProof) != expServerProof) mismatches.Add("serverProof");

                if (mismatches.Count == 0)
                {
                    Record(label, true, null);
                }
                else
                {
                    Record(label, false, "mismatch: " + string.Join(", ", mismatches.ToArray()));
                }
            }
            catch (Exception ex)
            {
                Record(label, false, "unexpected error: " + ex.Message);
            }
        }
    }

    private static void RunFrameTests(string prefix, System.Collections.IList items)
    {
        if (items == null || items.Count == 0)
        {
            Record(prefix, false, "missing or empty section");
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i] as Dictionary<string, object>;
            string name = GetString(item, "name") ?? "(unnamed)";
            string label = prefix + "/" + name;
            try
            {
                string encB64 = GetString(item, "enc_key_b64");
                string macB64 = GetString(item, "mac_key_b64");
                string ivB64 = GetString(item, "iv_b64");
                string plaintextUtf8 = GetString(item, "plaintext_utf8");
                string expCtB64 = GetString(item, "expected_ct_b64");
                string expMacB64 = GetString(item, "expected_mac_b64");

                if (item == null || encB64 == null || macB64 == null || ivB64 == null ||
                    plaintextUtf8 == null || expCtB64 == null || expMacB64 == null ||
                    !item.ContainsKey("direction") || !item.ContainsKey("seq"))
                {
                    Record(label, false, "missing fields");
                    continue;
                }

                byte[] encKey = Convert.FromBase64String(encB64);
                byte[] macKey = Convert.FromBase64String(macB64);
                byte[] iv = Convert.FromBase64String(ivB64);
                byte dir = Convert.ToByte(item["direction"]);
                ulong seq = Convert.ToUInt64(item["seq"]);

                var sender = new SayWarpCryptoWin(encKey, macKey);
                var receiver = new SayWarpCryptoWin(encKey, macKey);

                Dictionary<string, object> sealedEnv = sender.SealWithIV(
                    Encoding.UTF8.GetBytes(plaintextUtf8),
                    dir,
                    seq,
                    iv);

                string actualCt = sealedEnv["ct"] as string;
                string actualMac = sealedEnv["mac"] as string;

                var mismatches = new List<string>();
                if (actualCt != expCtB64) mismatches.Add("ct");
                if (actualMac != expMacB64) mismatches.Add("mac");

                var openEnv = new Dictionary<string, object>
                {
                    { "s", seq },
                    { "iv", ivB64 },
                    { "ct", expCtB64 },
                    { "mac", expMacB64 }
                };
                byte[] decrypted = receiver.Open(openEnv, dir);
                string decryptedStr = Encoding.UTF8.GetString(decrypted);
                if (decryptedStr != plaintextUtf8) mismatches.Add("decrypted_plaintext");

                if (mismatches.Count == 0)
                {
                    Record(label, true, null);
                }
                else
                {
                    Record(label, false, "mismatch: " + string.Join(", ", mismatches.ToArray()));
                }
            }
            catch (Exception ex)
            {
                Record(label, false, "unexpected error: " + ex.Message);
            }
        }
    }

    private static string MapOpenErrorCode(SayWarpOpenErrorCode code)
    {
        switch (code)
        {
            case SayWarpOpenErrorCode.MacMismatch: return "mac_mismatch";
            case SayWarpOpenErrorCode.ReplayDetected: return "replay_detected";
            case SayWarpOpenErrorCode.InvalidFrame: return "invalid_frame";
            case SayWarpOpenErrorCode.DecryptionFailed: return "decryption_failed";
            default: return "unknown_error";
        }
    }

    private static void RunFrameRejectTests(string prefix, System.Collections.IList items)
    {
        if (items == null || items.Count == 0)
        {
            Record(prefix, false, "missing or empty section");
            return;
        }

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i] as Dictionary<string, object>;
            string name = GetString(item, "name") ?? "(unnamed)";
            string label = prefix + "/" + name;
            try
            {
                string encB64 = GetString(item, "enc_key_b64");
                string macB64 = GetString(item, "mac_key_b64");
                string expectedErr = GetString(item, "expected_error");
                var frame = (item != null && item.ContainsKey("frame")) ? (item["frame"] as Dictionary<string, object>) : null;

                if (item == null || encB64 == null || macB64 == null ||
                    expectedErr == null || frame == null || !item.ContainsKey("direction"))
                {
                    Record(label, false, "missing fields");
                    continue;
                }

                byte[] encKey = Convert.FromBase64String(encB64);
                byte[] macKey = Convert.FromBase64String(macB64);
                byte dir = Convert.ToByte(item["direction"]);
                System.Collections.IList setupFrames = GetList(item, "setup_valid_frames");

                var receiver = new SayWarpCryptoWin(encKey, macKey);

                bool setupFailed = false;
                if (setupFrames != null)
                {
                    for (int s = 0; s < setupFrames.Count; s++)
                    {
                        var sf = setupFrames[s] as Dictionary<string, object>;
                        try
                        {
                            receiver.Open(sf, dir);
                        }
                        catch (Exception sex)
                        {
                            Record(label, false, "setup frame #" + s + " failed: " + sex.Message);
                            setupFailed = true;
                            break;
                        }
                    }
                }
                if (setupFailed) continue;

                try
                {
                    receiver.Open(frame, dir);
                    Record(label, false, "expected error '" + expectedErr + "', but Open succeeded");
                }
                catch (SayWarpCryptoException cex)
                {
                    string actualErr = MapOpenErrorCode(cex.Code);
                    if (actualErr == expectedErr)
                    {
                        Record(label, true, null);
                    }
                    else
                    {
                        Record(label, false, "expected '" + expectedErr + "', got '" + actualErr + "'");
                    }
                }
            }
            catch (Exception ex)
            {
                Record(label, false, "unexpected error: " + ex.Message);
            }
        }
    }
}
