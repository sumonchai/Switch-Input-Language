using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SwitchInputLanguage
{
    public class KeyboardHook : IDisposable
    {
        // ── Hook ──────────────────────────────────────────────────────────────
        private const int  WH_KEYBOARD_LL = 13;
        private const int  WM_KEYDOWN     = 0x0100;
        private const int  WM_KEYUP       = 0x0101;
        private const uint VK_CAPITAL     = 0x14;
        private const uint VK_LWIN        = 0x5B;
        private const uint VK_SPACE       = 0x20;

        // ── SendInput ─────────────────────────────────────────────────────────
        private const uint     INPUT_KEYBOARD  = 1;
        private const uint     KEYEVENTF_KEYUP = 0x0002;
        private const uint     KEYEVENTF_SCANCODE = 0x0008;
        private const uint     KEYEVENTF_EXTENDEDKEY = 0x0001;
        private static readonly UIntPtr OwnMark = (UIntPtr)0xCAFEF00D; // marker injection ของเรา

        // ── P/Invoke ──────────────────────────────────────────────────────────
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, LowLevelKeyboardProc fn, IntPtr mod, uint tid);
        [DllImport("user32.dll")] static extern bool   UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int c, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string n);

        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint   GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        // หมายเหตุ: เคยใช้ GetKeyboardLayout / AttachThreadInput / ActivateKeyboardLayout /
        // PostMessage / GetCurrentThreadId ในกลไกสลับภาษาแบบเดิม — ลบออกแล้ว เพราะการแนบ
        // input thread เข้าสู่หน้าต่าง foreground (egui/wgpu) ทำให้หน้าต่างนั้นค้างถาวร
        // — ดู switch ใน SwitchLanguage()
        [DllImport("user32.dll")] static extern uint   SendInput(uint n, INPUT[] inputs, int size);

        // ── Structs ───────────────────────────────────────────────────────────
        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public UIntPtr extra; }

        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT { public uint type; public INPUTUNION u; }

        // union ต้องใหญ่เท่า MOUSEINPUT (member ที่ใหญ่สุด) เพื่อให้ sizeof(INPUT) ถูกต้อง
        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public MOUSEINPUT mi;   // padding ให้ union ถูกขนาด
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT { public int dx, dy, mouseData, dwFlags, time; public UIntPtr extra; }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public UIntPtr extra; }

        // ── State ─────────────────────────────────────────────────────────────
        private readonly LowLevelKeyboardProc _proc;
        private IntPtr   _hook;
        private bool     _isDown;
        private DateTime _downTime;
        public  bool     Paused { get; set; }
        public  bool     Passthrough { get; set; }

        private DateTime _lastRemoteCheck;
        private bool     _lastRemoteResult;
        private readonly object _remoteLock = new object(); // กัน race ตอนเรียกจาก thread pool

        public KeyboardHook()
        {
            _proc = Callback;
            using var p = Process.GetCurrentProcess();
            using var m = p.MainModule;
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(m.ModuleName), 0);
        }

        public void Dispose() => UnhookWindowsHookEx(_hook);
        public void ResetState() { _isDown = false; }

        // ── Hook callback ─────────────────────────────────────────────────────
        private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                // injection ของเราเอง → ปล่อยผ่านทันที
                if (kb.extra == OwnMark)
                    return CallNextHookEx(_hook, nCode, wParam, lParam);

                // ── CapsLock ───────────────────────────────────────────────
                if (kb.vkCode == VK_CAPITAL)
                {
                    if (Passthrough)
                        return CallNextHookEx(_hook, nCode, wParam, lParam);

                    if (Paused)
                        return (IntPtr)1;

                    // หมายเหตุ: IsForegroundRemoteDesktop() ย้ายไปเรียกในงานของ key-up แล้ว
                    // — ห้ามเรียกใน callback เพราะแตะ Process API ซึ่งอาจค้าง thread ของ hook

                    if (wParam == (IntPtr)WM_KEYDOWN)
                    {
                        if (!_isDown) { _isDown = true; _downTime = DateTime.Now; }
                        return (IntPtr)1;
                    }

                    if (wParam == (IntPtr)WM_KEYUP && _isDown)
                    {
                        _isDown = false;
                        double held = (DateTime.Now - _downTime).TotalMilliseconds;
                        bool shortPress = held < Settings.HoldMs;

                        // ── LL hook ต้องคืนทันที ห้ามแตะ thread อื่นใน callback ───────────
                        // AttachThreadInput / Process.GetProcessById / ActivateKeyboardLayout
                        // เป็นงานที่เรียกเข้าสู่ thread ของหน้าต่าง foreground — ถ้าหน้าต่างนั้น
                        // (เช่น แอปที่ใช้ render loop เองแบบ egui/wgpu อย่าง PdfCraft) ตอบสนอง
                        // ผิดปกติ ทั้ง callback จะค้างและทำให้หน้าต่างนั้นค้างตาม (เจอจริง:
                        // กดสลับภาษาใน PdfCraft แล้วหน้าต่างหยุดตอบสนอง)
                        // วิธีแก้: คืนทันที + ทำงานจริงใน thread pool หลัง hook คืนแล้ว
                        System.Threading.Tasks.Task.Run(() =>
                        {
                            try
                            {
                                // ให้ hook คืนและ key-up ของ CapsLock ถูกประมวลผลก่อนแตะ thread อื่น
                                System.Threading.Thread.Sleep(20);
                                bool remote = IsForegroundRemoteDesktop();
                                if (remote)
                                    SendToRemote(shortPress);
                                else if (shortPress)
                                    SwitchLanguage();
                                else
                                    ToggleCapsLock();
                            }
                            catch (Exception ex)
                            {
                                Program.Log("SWITCH-ERR: " + ex);
                            }
                        });

                        return (IntPtr)1;
                    }
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // ── เปลี่ยนภาษา ──────────────────────────────────────────────────────
        // กลไก: inject "Win+Space" — ทางเดียวกับที่ผู้ใช้กดเอง ทุกหน้าต่างตอบสนองเหมือนปกติ
        // เดิมใช้ AttachThreadInput + ActivateKeyboardLayout เข้าสู่ thread ของหน้าต่าง
        // foreground → หน้าต่างที่มี render loop ของตัวเอง (PdfCraft = Rust egui/wgpu)
        // ค้างถาวร (ยืนยันจาก Windows Event Log: pdfcraft.exe 0.18.1.0 — AppHangB1
        // และ AppHangTransient เกิดเฉพาะตอนแอปนี้รัน; ตอนปิดแอปแล้วพิมพ์ได้ปกติ)
        // Win+Space ไม่แตะ thread ของแอปอื่นเลย จึงไม่มีทางล็อกหน้าต่างของใคร
        // หมายเหตุ: ไม่ต้อง delay/sleep — ส่ง 4 events ในครั้งเดียว Windows ประมวลผลเรียงกันถูกเอง
        private static void SwitchLanguage()
        {
            var inputs = new[]
            {
                MakeKey(VK_LWIN, 0),
                MakeKey(VK_SPACE, 0),
                MakeKey(VK_SPACE, KEYEVENTF_KEYUP),
                MakeKey(VK_LWIN, KEYEVENTF_KEYUP),
            };
            SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
        }

        // ── Toggle Caps Lock ──────────────────────────────────────────────────
        private static void ToggleCapsLock()
        {
            // รัน task หลัง callback return เพื่อหลีกเลี่ยง re-entrancy
            System.Threading.Tasks.Task.Run(() =>
            {
                System.Threading.Thread.Sleep(20);
                var inputs = new[]
                {
                    MakeKey(VK_CAPITAL, 0),
                    MakeKey(VK_CAPITAL, KEYEVENTF_KEYUP),
                };
                SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            });
        }

        private static void SendToRemote(bool shortPress)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                System.Threading.Thread.Sleep(40);
                if (shortPress)
                {
                    // ใช้ scancode → bypass LLKHF_INJECTED filter ของ RustDesk
                    SendInput(1, new[] { MakeScanKey(0xE05B, 0) }, Marshal.SizeOf(typeof(INPUT)));
                    System.Threading.Thread.Sleep(30);
                    SendInput(1, new[] { MakeScanKey(0x0039, 0) }, Marshal.SizeOf(typeof(INPUT)));
                    System.Threading.Thread.Sleep(30);
                    SendInput(1, new[] { MakeScanKey(0x0039, KEYEVENTF_KEYUP) }, Marshal.SizeOf(typeof(INPUT)));
                    System.Threading.Thread.Sleep(30);
                    SendInput(1, new[] { MakeScanKey(0xE05B, KEYEVENTF_KEYUP) }, Marshal.SizeOf(typeof(INPUT)));
                }
                else
                {
                    var inputs = new[]
                    {
                        MakeKey(VK_CAPITAL, 0),
                        MakeKey(VK_CAPITAL, KEYEVENTF_KEYUP),
                    };
                    SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
                }
            });
        }

        private bool IsForegroundRemoteDesktop()
        {
            // ถูกเรียกจาก thread pool ได้ (หลังย้ายออกจาก LL hook callback) → กัน race ของ cache
            lock (_remoteLock)
            {
                if ((DateTime.Now - _lastRemoteCheck).TotalMilliseconds < 500)
                    return _lastRemoteResult;

                _lastRemoteCheck = DateTime.Now;
                try
                {
                    IntPtr hWnd = GetForegroundWindow();
                    if (hWnd == IntPtr.Zero) { _lastRemoteResult = false; return false; }
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    using var p = Process.GetProcessById((int)pid);
                    string name = p.ProcessName.ToLowerInvariant();
                    _lastRemoteResult = name == "mstsc" || name == "msrdc" || name == "teamviewer"
                        || name == "anydesk" || name == "vncviewer" || name == "winvnc"
                        || name == "rustdesk" || name == "parsec" || name == "splashtop"
                        || name == "tvnserver" || name == "nxplayer";
                    return _lastRemoteResult;
                }
                catch { _lastRemoteResult = false; return false; }
            }
        }

        private static INPUT MakeKey(uint vk, uint flags) => new INPUT
        {
            type = INPUT_KEYBOARD,
            u    = new INPUTUNION { ki = new KEYBDINPUT { wVk = (ushort)vk, dwFlags = flags, extra = OwnMark } }
        };

        private static INPUT MakeScanKey(uint scan, uint flags) => new INPUT
        {
            type = INPUT_KEYBOARD,
            u    = new INPUTUNION { ki = new KEYBDINPUT { wScan = (ushort)scan, dwFlags = flags | KEYEVENTF_SCANCODE | (scan > 0xFF ? KEYEVENTF_EXTENDEDKEY : 0), extra = OwnMark } }
        };
    }
}
