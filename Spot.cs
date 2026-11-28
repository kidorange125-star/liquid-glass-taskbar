using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Global "spotlight": Alt+Space opens a liquid-glass search bar. iOS-style glass: clear body, bezel lensing with
// chromatic dispersion, angle-dependent specular edge, adaptive tint, soft shadow - and it MORPHS (spring height,
// sliding selection highlight, fade in/out) as the results change.
sealed partial class Spot : Form
{
    // ---------- layout (unscaled px) ----------
    const int WIDTH = 720, INPUT_H = 70, ROW_H = 52, HDR_H = 28, MAX_ROWS = 8, PAD_B = 12, RADIUS = 30, M = 64, GM = 30;
    readonly float S;
    int W, maxH;
    int G => (int)(GM * S);

    enum Kind { App, Window, Bookmark, File, Calc, Web, Ask }
    sealed class Item { public Kind K; public string Title, Sub, Target; public IntPtr H; public int Score; }

    string q = ""; int sel; bool caret = true, movedSel;
    List<Item> sync = new(), files = new(), items = new();
    int serial; System.Threading.Timer debounce;
    readonly System.Windows.Forms.Timer blink = new() { Interval = 530 };
    readonly System.Windows.Forms.Timer anim = new() { Interval = 8 };

    // animation state
    float animH, velH, targetH, appear, selY, selH; bool closing, dirty; long lastTick;
    float animW, velW;                       // width morphs too: grows out of a small pill, shrinks back into it
    float PillW => 150 * S;

    // snapshot of the screen behind the bar (sharp + lightly blurred)
    byte[] snap, blur; int snapW, snapH, winX, winY;

    // ---------- native ----------
    [DllImport("user32")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
    [DllImport("user32")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref PT pDst, ref SZ sz, IntPtr src, ref PT pSrc, int key, ref BL b, int flags);
    [DllImport("user32")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32")] static extern uint GetDpiForSystem();
    [DllImport("user32")] static extern bool EnumWindows(EnumCb cb, IntPtr l);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr h, int c);
    [DllImport("user32")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int sz);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32")] static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int rop);
    [DllImport("gdi32")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BMI bi, uint u, out IntPtr bits, IntPtr sec, uint off);
    delegate bool EnumCb(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct PT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SZ { public int W, H; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BL { public byte Op, Flags, Alpha, Fmt; }
    [StructLayout(LayoutKind.Sequential)] struct BMI { public int Size, W, H; public short Planes, Bpp; public int Comp, ImgSize, XPpm, YPpm, ClrUsed, ClrImp; }

    protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x80000 | 0x80 | 0x8; c.Style = unchecked((int)0x80000000); return c; } }

    public Spot()
    {
        S = Math.Max(1f, GetDpiForSystem() / 96f);
        W = (int)(WIDTH * S); maxH = (int)((INPUT_H + MAX_ROWS * ROW_H + 6 * HDR_H + PAD_B) * S);
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; KeyPreview = true;
        Size = new Size(W, maxH); Location = new Point(-5000, -5000);
        blink.Tick += (s, e) => { if (Visible) { caret = !caret; dirty = true; } };
        anim.Tick += (s, e) => Tick();
        _ = Handle;
        Task.Run(LoadApps);
        // warm up the JIT + thread pool so the very first Alt+Space opens instantly
        try
        {
            int mg = (int)(M * S); snapW = W + 2 * mg; snapH = maxH + 2 * mg;
            snap = new byte[snapW * snapH * 4]; MakeBlur();
            animW = W; animH = INPUT_H * S; RenderFrame();
        }
        catch { }
        snap = null; blur = null;
        SetWindowDisplayAffinity(Handle, 0x11);          // WDA_EXCLUDEFROMCAPTURE: lets us capture the live backdrop without seeing ourselves
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); if (!RegisterHotKey(Handle, 0x5A17, 0x1 | 0x4000, 0x20)) try { File.AppendAllText(Path.Combine(Path.GetTempPath(), "lgt-hotkey.log"), DateTime.Now + " Alt+Space is taken by another app" + Environment.NewLine); } catch { } }   // Alt+Space (MOD_ALT | MOD_NOREPEAT)
    protected override void OnHandleDestroyed(EventArgs e) { UnregisterHotKey(Handle, 0x5A17); base.OnHandleDestroyed(e); }
    protected override void WndProc(ref Message m) { if (m.Msg == 0x312 && (int)m.WParam == 0x5A17) { Toggle(); return; } base.WndProc(ref m); }
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] static extern bool AttachThreadInput(uint a, uint b, bool attach);
    [DllImport("user32")] static extern bool BringWindowToTop(IntPtr h);
    [DllImport("kernel32")] static extern uint GetCurrentThreadId();
    [DllImport("user32")] static extern void SwitchToThisWindow(IntPtr h, bool altTab);
    long lostFocusSince;
    long openedAt;
    // reliable foreground: borrow the current foreground thread's input state for a moment (the documented-safe dance)
    void TakeFocus()
    {
        if (!Visible) return;
        IntPtr fg = GetForegroundWindow();
        if (fg == Handle) { Activate(); return; }
        uint me = GetCurrentThreadId(), other = GetWindowThreadProcessId(fg, out _);
        bool attached = other != 0 && other != me && AttachThreadInput(me, other, true);
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);
        BringWindowToTop(Handle); SetForegroundWindow(Handle); Activate(); Focus();
        if (attached) AttachThreadInput(me, other, false);
    }
    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (FpsLog != null)
        {
            IntPtr fg = GetForegroundWindow(); GetWindowThreadProcessId(fg, out uint fpid); string pn = "?"; try { pn = Process.GetProcessById((int)fpid).ProcessName; } catch { }
            var cls = new StringBuilder(64); GetClassName(fg, cls, 64);
            File.AppendAllText(FpsLog, $"DEACT {DateTime.Now:HH:mm:ss.fff} fg={pn} class={cls}" + Environment.NewLine);
        }
        // ignore the focus blip while we're still taking the foreground right after opening
        if ((Stopwatch.GetTimestamp() - openedAt) * 1000 / Stopwatch.Frequency < 350) { BeginInvoke(new Action(TakeFocus)); return; }
        if (Visible) Close_();
    }
    protected override bool ShowWithoutActivation => false;

    void Toggle() { if (Visible && !closing) Close_(); else Open(); }
    // click-away / Esc: morph closed but keep an Ask answer (it keeps streaming); Alt+Space brings it back
    void Close_() { if (!Visible) return; if (FpsLog != null) File.AppendAllText(FpsLog, "CLOSE " + DateTime.Now.ToString("HH:mm:ss.fff") + Environment.NewLine + Environment.StackTrace + Environment.NewLine); closing = true; Interlocked.Increment(ref serial); dirty = true; }   // fades out, then hides in Tick()

    // ---------- open: grab the screen behind the bar ----------
    void Open()
    {
        bool keepAsk = askMode && (Stopwatch.GetTimestamp() - askStart) / Stopwatch.Frequency < 15 * 60;
        if (keepAsk) { q = ""; cpos = 0; anchor = -1; caret = true; closing = false; }
        else
        {
            CancelAsk();
            q = ""; cpos = 0; anchor = -1; sel = 0; movedSel = false; sync.Clear(); files.Clear(); items.Clear(); caret = true; closing = false;
        }
        textScroll = 0;
        var scr = Screen.PrimaryScreen.Bounds;
        winX = scr.Left + (scr.Width - W) / 2; winY = scr.Top + (int)(scr.Height * 0.12);
        int mg = (int)(M * S);
        snapW = W + 2 * mg; snapH = maxH + 2 * mg;
        CaptureBackdrop(); MakeBlur();
        targetH = CurH(); animH = INPUT_H * S * 0.86f; velH = 0; appear = 0.45f; animW = PillW; velW = 0;
        var l = Layout(); selY = l.Count > 0 ? l[0].Y * S : 0; selH = ROW_H * S;
        lastTick = Stopwatch.GetTimestamp(); dirty = true;
        Tick(true);
        Visible = true; openedAt = Stopwatch.GetTimestamp(); lostFocusSince = 0; TakeFocus(); blink.Start(); anim.Start(); StartLive();
        // Windows sometimes refuses the first attempt (foreground lock); check again shortly and retry
        var retry = new System.Windows.Forms.Timer { Interval = 120 }; int tries = 0;
        retry.Tick += (s2, e2) => { if (!Visible || closing || GetForegroundWindow() == Handle || ++tries > 4) { retry.Stop(); retry.Dispose(); return; } TakeFocus(); if (tries >= 2 && GetForegroundWindow() != Handle) SwitchToThisWindow(Handle, true); };
        retry.Start();
    }

    // live backdrop: the bar is excluded from screen capture, so we can keep grabbing what is behind it every frame
    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    IntPtr capDc, capDib, capBits; int capW, capH, capRows; long lastCap; public bool LiveFrozen; static readonly string FpsLog = Environment.GetEnvironmentVariable("LGT_FPS"); int fpsN; long fpsT; long tCap, tBlur, tRen, tUlw; int nRen; static double Ms(long t) => t * 1000.0 / Stopwatch.Frequency;
    void CaptureBackdrop()
    {
        if (capDib == IntPtr.Zero || capW != snapW || capH != snapH)
        {
            if (capDib != IntPtr.Zero) { DeleteObject(capDib); DeleteDC(capDc); }
            IntPtr s0 = GetDC(IntPtr.Zero); capDc = CreateCompatibleDC(s0);
            var bi = new BMI { Size = 40, W = snapW, H = -snapH, Planes = 1, Bpp = 32 };
            capDib = CreateDIBSection(s0, ref bi, 0, out capBits, IntPtr.Zero, 0); SelectObject(capDc, capDib);
            ReleaseDC(IntPtr.Zero, s0); capW = snapW; capH = snapH;
        }
        int mg = (int)(M * S);
        IntPtr sdc = GetDC(IntPtr.Zero);
        // only the rows the glass (plus lens margin) currently covers: far less to read back from the compositor
        int rows = Math.Min(snapH, (int)(Math.Max(animH, targetH) + 2 * mg + 8));
        BitBlt(capDc, 0, 0, snapW, rows, sdc, winX - mg, winY - mg, 0x00CC0020);
        ReleaseDC(IntPtr.Zero, sdc);
        if (snap == null || snap.Length != snapW * snapH * 4) snap = new byte[snapW * snapH * 4];
        Marshal.Copy(capBits, snap, 0, snapW * rows * 4);
        capRows = rows;
        lastCap = Stopwatch.GetTimestamp();
    }

    volatile bool liveRun, newBackdrop; Thread liveThread;
    void StartLive()
    {
        if (LiveFrozen || (liveThread != null && liveThread.IsAlive)) { liveRun = !LiveFrozen; return; }
        liveRun = true;
        liveThread = new Thread(() =>
        {
            while (liveRun)
            {
                long a0 = Stopwatch.GetTimestamp();
                try { CaptureBackdrop(); long a1 = Stopwatch.GetTimestamp(); MakeBlur(); long a2 = Stopwatch.GetTimestamp(); tCap += a1 - a0; tBlur += a2 - a1; newBackdrop = true; } catch { }
                int spent = (int)((Stopwatch.GetTimestamp() - a0) * 1000 / Stopwatch.Frequency);
                Thread.Sleep(Math.Max(1, 25 - spent));
            }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        liveThread.Start();
    }

    // blur is kept at quarter resolution (cheap: opens instantly) and sampled bilinearly in full-res coordinates
    const int BF = 4; int blurW, blurH;
    void MakeBlur()
    {
        blurW = (snapW + BF - 1) / BF; blurH = (snapH + BF - 1) / BF; int useH = capRows > 0 ? Math.Min(snapH, capRows) : snapH; int bhUse = Math.Min(blurH, (useH + BF - 1) / BF + 1);
        var small = new byte[blurW * blurH * 4];
        Parallel.For(0, bhUse, y =>
        {
            for (int x = 0; x < blurW; x++)
            {
                int sb = 0, sg = 0, sr = 0, n = 0;
                for (int j = 0; j < BF; j++) { int yy = y * BF + j; if (yy >= snapH) break; for (int i = 0; i < BF; i++) { int xx = x * BF + i; if (xx >= snapW) break; int q = (yy * snapW + xx) * 4; sb += snap[q]; sg += snap[q + 1]; sr += snap[q + 2]; n++; } }
                int o = (y * blurW + x) * 4; small[o] = (byte)(sb / n); small[o + 1] = (byte)(sg / n); small[o + 2] = (byte)(sr / n); small[o + 3] = 255;
            }
        });
        blur = BoxBlur(small, blurW, blurH, Math.Max(2, (int)(9 * S / BF + 0.5f)), 3);
    }
    void BlurAt3(float fx, float fy, out float b, out float g, out float r)
    {
        fx = fx / BF - 0.5f; fy = fy / BF - 0.5f;
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, blurW - 2), y0 = Math.Clamp((int)MathF.Floor(fy), 0, blurH - 2);
        float ax = Math.Clamp(fx - x0, 0, 1), ay = Math.Clamp(fy - y0, 0, 1);
        float w00 = (1 - ax) * (1 - ay), w10 = ax * (1 - ay), w01 = (1 - ax) * ay, w11 = ax * ay;
        int r0 = (y0 * blurW + x0) * 4, r1 = r0 + blurW * 4; var bl = blur;
        b = bl[r0] * w00 + bl[r0 + 4] * w10 + bl[r1] * w01 + bl[r1 + 4] * w11;
        g = bl[r0 + 1] * w00 + bl[r0 + 5] * w10 + bl[r1 + 1] * w01 + bl[r1 + 5] * w11;
        r = bl[r0 + 2] * w00 + bl[r0 + 6] * w10 + bl[r1 + 2] * w01 + bl[r1 + 6] * w11;
    }
    float BlurAt(float fx, float fy, int c)
    {
        fx = fx / BF - 0.5f; fy = fy / BF - 0.5f;
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, blurW - 2), y0 = Math.Clamp((int)MathF.Floor(fy), 0, blurH - 2);
        float ax = Math.Clamp(fx - x0, 0, 1), ay = Math.Clamp(fy - y0, 0, 1);
        int r0 = (y0 * blurW + x0) * 4 + c, r1 = r0 + blurW * 4;
        return (blur[r0] * (1 - ax) + blur[r0 + 4] * ax) * (1 - ay) + (blur[r1] * (1 - ax) + blur[r1 + 4] * ax) * ay;
    }

    static byte[] BoxBlur(byte[] src, int w, int h, int r, int passes)
    {
        var a = (byte[])src.Clone(); var b = new byte[a.Length];
        for (int p = 0; p < passes; p++) { Pass(a, b, w, h, r, true); Pass(b, a, w, h, r, false); }
        return a;
    }
    static void Pass(byte[] s, byte[] d, int w, int h, int r, bool horiz)
    {
        int len = horiz ? w : h, lines = horiz ? h : w, stride = horiz ? 4 : w * 4, ls = horiz ? w * 4 : 4;
        float inv = 1f / (2 * r + 1);
        Parallel.For(0, lines, line =>
        {
            for (int c = 0; c < 3; c++)
            {
                int baseI = line * ls + c; float sum = 0;
                for (int i = -r; i <= r; i++) sum += s[baseI + Math.Clamp(i, 0, len - 1) * stride];
                for (int i = 0; i < len; i++)
                {
                    d[baseI + i * stride] = (byte)(sum * inv);
                    sum += s[baseI + Math.Min(i + r + 1, len - 1) * stride] - s[baseI + Math.Max(i - r, 0) * stride];
                }
            }
        });
        for (int i = 3; i < d.Length; i += 4) d[i] = 255;
    }

    // ---------- layout ----------
    static string Cat(Kind k) => k switch { Kind.Ask => "Ask Claude", Kind.Calc => "Calculator", Kind.App => "Applications", Kind.Window => "Open Windows", Kind.Bookmark => "Bookmarks", Kind.File => "Files & Folders", _ => "Web" };
    List<(bool Hdr, int Idx, float Y, float H)> Layout()
    {
        var l = new List<(bool, int, float, float)>(); float y = INPUT_H; string last = null;
        for (int i = 0; i < items.Count; i++)
        {
            string c = Cat(items[i].K);
            if (c != last) { l.Add((true, i, y, HDR_H)); y += HDR_H; last = c; }
            l.Add((false, i, y, ROW_H)); y += ROW_H;
        }
        return l;
    }
    float CurH() { if (askMode) return AskHeight(); if (items.Count == 0) return INPUT_H * S; var l = Layout(); var e = l[^1]; return (e.Y + e.H + PAD_B) * S; }

    // ---------- the morph loop ----------
    void Render() { targetH = CurH(); dirty = true; }

    void Tick(bool force = false)
    {
        long now = Stopwatch.GetTimestamp(); float dt = Math.Clamp((now - lastTick) / (float)Stopwatch.Frequency, 0.001f, 0.05f); lastTick = now;
        bool moving = false;
        // the backdrop thread hands us a fresh blurred copy of what's behind the glass (~40x a second)
        if (askMode && !askDone) dirty = true;                       // thinking animation
        UpdateGlow(dt);
        if (Visible && !closing && (now - openedAt) * 1000 / Stopwatch.Frequency > 800)
        {
            if (GetForegroundWindow() != Handle) { if (lostFocusSince == 0) lostFocusSince = now; else if ((now - lostFocusSince) * 1000 / Stopwatch.Frequency > 250) { lostFocusSince = 0; Close_(); } }
            else lostFocusSince = 0;
        }
        if (newBackdrop)
        {
            newBackdrop = false; dirty = true;
            if (FpsLog != null) { fpsN++; if (now - fpsT > Stopwatch.Frequency) { File.AppendAllText(FpsLog, $"backdrop {fpsN} fps  cap={Ms(tCap) / Math.Max(1, fpsN):F1} blur={Ms(tBlur) / Math.Max(1, fpsN):F1} render={Ms(tRen) / Math.Max(1, nRen):F1} ulw={Ms(tUlw) / Math.Max(1, nRen):F1} frames={nRen}\n"); tCap = tBlur = tRen = tUlw = 0; nRen = 0; fpsN = 0; fpsT = now; } }
        }
        // height: under-damped spring => a little overshoot, like iOS
        float tH = closing ? INPUT_H * S * 0.86f : targetH, tW = closing ? PillW : (askMode ? AskTargetW() : W);
        int steps = Math.Max(1, (int)Math.Ceiling(dt / 0.006f)); float sdt = dt / steps;          // fixed small substeps keep the springs stable on slow frames
        for (int i = 0; i < steps; i++)
        {
            float acc = 520f * (tH - animH) - 30f * velH; velH += acc * sdt; animH += velH * sdt;
            float accW = (closing ? 190f : 340f) * (tW - animW) - (closing ? 19f : 21f) * velW; velW += accW * sdt; animW += velW * sdt;  // softer, bouncier: the "liquid" stretch
        }
        animH = Math.Clamp(animH, INPUT_H * S * 0.5f, maxH); animW = Math.Clamp(animW, PillW * 0.6f, W);
        if (Math.Abs(tH - animH) < 0.4f && Math.Abs(velH) < 4f) { animH = tH; velH = 0; } else moving = true;
        if (Math.Abs(tW - animW) < 0.4f && Math.Abs(velW) < 4f) { animW = tW; velW = 0; } else moving = true;
        // fade in / out (fade is quick on open, and on close it waits for the shrink)
        float ta = closing ? 0f : 1f; appear += (ta - appear) * (1 - MathF.Exp(-dt * (closing ? 6f : 22f)));
        if (Math.Abs(ta - appear) < 0.01f) appear = ta; else moving = true;
        if (closing && (appear <= 0.02f || animW <= PillW * 1.03f && appear < 0.35f)) { liveRun = false; anim.Stop(); blink.Stop(); Visible = false; closing = false; return; }
        // selection highlight glides between rows
        var l = Layout(); float ty = selY, th = selH;
        foreach (var e in l) if (!e.Hdr && e.Idx == sel) { ty = e.Y * S; th = ROW_H * S; }
        float k = 1 - MathF.Exp(-dt * 26f); selY += (ty - selY) * k; selH += (th - selH) * k;
        if (Math.Abs(ty - selY) > 0.3f || Math.Abs(th - selH) > 0.3f) moving = true; else { selY = ty; selH = th; }
        if (moving || dirty || force) { dirty = false; Frame(); }
    }

    // ---------- glass ----------
    static float Sm(float a, float b, float x) { float t = Math.Clamp((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }

    unsafe void GlassInto(byte* dst, int stride, int hh)
    {
        int g = G, bw = W + 2 * g, bh = hh + 2 * g, mg = (int)(M * S);
        IntPtr basePtr = (IntPtr)dst;
        float hx = animW / 2f, hy = hh / 2f, cx = g + W / 2f, cy = g + hy, r = Math.Min(RADIUS * S, hy);
        float bezel = Math.Min(13 * S, hy * 0.42f), lensL = 11 * S, line = 1.3f * S;
        float lx = -0.62f, ly = -0.78f;                                   // light from the top-left
        // Siri-style glow: colours travel around the edge, bleeding outward and a little inward
        float askDarkF = askDark * 0.42f;
        float gA = 0f, gPh = glowPhase, gIn = 8 * S, gOut = 17 * S;
        float breathe = 0.85f + 0.15f * MathF.Sin((float)(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency) * 3.1f);
        Parallel.For(0, bh, y =>
        {
            for (int x = 0; x < bw; x++)
            {
                float qx = Math.Abs(x + .5f - cx) - (hx - r), qy = Math.Abs(y + .5f - cy) - (hy - r);
                float ox = Math.Max(qx, 0), oy = Math.Max(qy, 0), len = MathF.Sqrt(ox * ox + oy * oy);
                float sd = len + Math.Min(Math.Max(qx, qy), 0) - r;
                byte* px = (byte*)basePtr + (long)y * stride; int o = x * 4;
                // soft drop shadow (offset down), composited under the glass
                float sh = 0;
                if (sd > -1.5f)   // only pixels on/outside the edge can show shadow
                {
                    float qy2 = Math.Abs(y + .5f - (cy + 9 * S)) - (hy - r), oy2 = Math.Max(qy2, 0), len2 = MathF.Sqrt(ox * ox + oy2 * oy2);
                    float sd2 = len2 + Math.Min(Math.Max(qx, qy2), 0) - r;
                    float t2 = 1 - Sm(-4 * S, g * 0.98f, sd2); sh = 0.34f * t2 * t2 * MathF.Sqrt(t2);
                }
                if (sd > 1)
                {
                    float ga = 0, gr = 0, gg = 0, gb = 0;
                    if (gA > 0 && sd < g)
                    {
                        float ang = MathF.Atan2(y + .5f - cy, x + .5f - cx) / (2 * MathF.PI) + 0.5f;
                        GlowColor(ang + gPh, out gr, out gg, out gb);
                        ga = gA * breathe * 0.9f * MathF.Exp(-(sd * sd) / (gOut * gOut));
                    }
                    float aOut = ga + sh * (1 - ga);
                    px[o] = (byte)(gb * ga); px[o + 1] = (byte)(gg * ga); px[o + 2] = (byte)(gr * ga); px[o + 3] = aOut > 0.002f ? (byte)(aOut * 255) : (byte)0; continue;
                }
                float depth = -sd;
                float sxn = x + .5f >= cx ? 1 : -1, syn = y + .5f >= cy ? 1 : -1, nx, ny;
                if (len > 0) { nx = sxn * ox / len; ny = syn * oy / len; } else if (qx > qy) { nx = sxn; ny = 0; } else { nx = 0; ny = syn; }
                float cov = Sm(-1f, 0.8f, depth);
                int bx = x - g + mg, by = y - g + mg;
                // clear body: backdrop barely blurred, a touch more vivid, adaptive darkening only as much as the text needs
                BlurAt3(bx, by, out float B, out float Gc, out float R);
                float lum = 0.114f * B + 0.587f * Gc + 0.299f * R;
                B = lum + (B - lum) * 1.35f; Gc = lum + (Gc - lum) * 1.35f; R = lum + (R - lum) * 1.35f;
                float dk = 0.10f + 0.34f * Math.Clamp((lum - 115) / 110f, 0, 1); dk += (1 - dk) * askDarkF;
                B += (16 - B) * dk; Gc += (18 - Gc) * dk; R += (24 - R) * dk;
                float veil = 0.05f + 0.05f * (1 - Sm(0, hh * 0.6f, y - g));       // soft sheen across the upper part
                B += (255 - B) * veil; Gc += (255 - Gc) * veil; R += (255 - R) * veil;
                if (gA > 0 && depth < 3 * gIn)
                {   // inner rim of the glow: tints the glass just inside the edge
                    float ang = MathF.Atan2(y + .5f - cy, x + .5f - cx) / (2 * MathF.PI) + 0.5f;
                    GlowColor(ang + gPh, out float gr, out float gg, out float gb);
                    float gi = gA * breathe * 0.85f * MathF.Exp(-(depth * depth) / (gIn * gIn));
                    B += (gb - B) * gi; Gc += (gg - Gc) * gi; R += (gr - R) * gi;
                }
                if (depth > bezel + 4 * line)
                {   // flat interior: no lens, no specular, fully covered -> cheap
                    B = Math.Clamp(B, 0, 255); Gc = Math.Clamp(Gc, 0, 255); R = Math.Clamp(R, 0, 255);
                    px[o] = (byte)B; px[o + 1] = (byte)Gc; px[o + 2] = (byte)R; px[o + 3] = 255; continue;
                }
                float tt = Math.Clamp(depth / bezel, 0, 1), u = 1 - tt;
                if (tt < 1)
                {
                    // bezel lens (iOS-style): the curved rim pulls in what is UNDER the glass from further inside, so the
                    // backdrop looks stretched toward the edge. Never samples outside the shape => no ghost copies.
                    // Dispersion is only a hint.
                    float off = lensL * (1 - MathF.Sqrt(Math.Max(0, 1 - u * u)));            // circular bezel profile: steep only at the very edge
                    BlurAt3(bx - nx * off, by - ny * off, out float rb, out float rg, out float rr);
                    float l2 = 0.114f * rb + 0.587f * rg + 0.299f * rr;                         // same vivid/tint treatment as the body
                    rb = l2 + (rb - l2) * 1.35f; rg = l2 + (rg - l2) * 1.35f; rr = l2 + (rr - l2) * 1.35f;
                    rb += (16 - rb) * dk; rg += (18 - rg) * dk; rr += (24 - rr) * dk;
                    float mix = Sm(0, 1, u) * 0.9f;
                    B += (rb + (255 - rb) * 0.08f - B) * mix; Gc += (rg + (255 - rg) * 0.08f - Gc) * mix; R += (rr + (255 - rr) * 0.08f - R) * mix;
                }
                // specular: bright when the edge faces the light, a weaker reflected glint on the opposite side
                float d = nx * lx + ny * ly, face = MathF.Pow(Math.Max(0, d), 1.4f), back = 0.5f * MathF.Pow(Math.Max(0, -d), 1.6f);
                float edge = MathF.Exp(-(depth * depth) / (line * line));
                float glow = MathF.Pow(u, 4f);
                float I = edge * (0.16f + 0.75f * (face + back)) + glow * (0.04f + 0.18f * (face + back));
                I = Math.Min(I, 1f);
                B += (255 - B) * I; Gc += (255 - Gc) * I; R += (255 - R) * I;
                B = Math.Clamp(B, 0, 255); Gc = Math.Clamp(Gc, 0, 255); R = Math.Clamp(R, 0, 255);
                // composite glass over its own shadow (premultiplied)
                float a = cov + (1 - cov) * sh;
                px[o] = (byte)(B * cov); px[o + 1] = (byte)(Gc * cov); px[o + 2] = (byte)(R * cov); px[o + 3] = (byte)(a * 255);
            }
        });
    }

    static GraphicsPath RR(RectangleF r, float rad)
    {
        var p = new GraphicsPath(); float d = Math.Max(0.01f, rad * 2);
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90); p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90); p.CloseFigure(); return p;
    }

    readonly Dictionary<string, Bitmap> iconCache = new();
    Bitmap IconFor(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        lock (iconCache)
        {
            if (iconCache.TryGetValue(path, out var b)) return b;
            try { using var ic = Icon.ExtractAssociatedIcon(path); b = ic?.ToBitmap(); } catch { b = null; }
            iconCache[path] = b; return b;
        }
    }

    static void T(Graphics g, string s, Font f, Brush b, RectangleF r, StringFormat sf)
    {
        using (var sh = new SolidBrush(Color.FromArgb(70, 0, 0, 0))) g.DrawString(s, f, sh, new RectangleF(r.X, r.Y + 1.2f, r.Width, r.Height), sf);   // legibility shadow
        g.DrawString(s, f, b, r, sf);
    }

    // ---- frame buffer: one persistent DIB that GDI+ and the glass shader both draw into, handed straight to the compositor ----
    IntPtr fDc, fDib, fBits; int fW, fH; Bitmap fBmp;
    Bitmap content; string contentKey; int itemsVer;
    [DllImport("gdi32")] static extern bool GdiFlush();

    void EnsureFrameDib(int bw, int bhMax)
    {
        if (fDib != IntPtr.Zero && fW == bw && fH == bhMax) return;
        fBmp?.Dispose(); if (fDib != IntPtr.Zero) { DeleteObject(fDib); DeleteDC(fDc); }
        IntPtr s0 = GetDC(IntPtr.Zero); fDc = CreateCompatibleDC(s0);
        var bi = new BMI { Size = 40, W = bw, H = -bhMax, Planes = 1, Bpp = 32 };
        fDib = CreateDIBSection(s0, ref bi, 0, out fBits, IntPtr.Zero, 0); SelectObject(fDc, fDib); ReleaseDC(IntPtr.Zero, s0);
        fBmp = new Bitmap(bw, bhMax, bw * 4, PixelFormat.Format32bppPArgb, fBits); fW = bw; fH = bhMax;
    }

    // renders the current state into the frame DIB; returns the used size
    unsafe Size RenderFrame()
    {
        int hh = Math.Max(2, (int)Math.Round(animH)), gm = G, bw = W + 2 * gm, bh = hh + 2 * gm;
        EnsureFrameDib(bw, maxH + 2 * gm + 4);
        GlassInto((byte*)fBits, bw * 4, hh);
        float s = S, rad = Math.Min(RADIUS * s, hh / 2f);
        float grow = Math.Clamp((animW - PillW) / (W - PillW), 0, 1), ca = askMode && PillMode ? 1f : Sm(0.45f, 0.95f, grow);
        if (ca > 0.01f)
        {
            // text/icons only change when the query, results or caret change: cache them as a layer
            string key = q + "\u0001" + caret + "\u0001" + itemsVer + "\u0001" + fieldVer + "\u0001" + AskKey();
            if (content == null || key != contentKey) { content ??= new Bitmap(W, maxH, PixelFormat.Format32bppPArgb); using (var cg = Graphics.FromImage(content)) cg.Clear(Color.Transparent); DrawContent(content, maxH); contentKey = key; }
            using var gb = Graphics.FromImage(fBmp);
            gb.SmoothingMode = SmoothingMode.AntiAlias;
            using var clip = RR(new RectangleF(gm + (W - animW) / 2f, gm, animW, hh), rad); gb.SetClip(clip);
            if (items.Count > 0 && !askMode)
            {
                // the selection highlight glides between rows (drawn per frame; everything else comes from the cache)
                int al(int v) => (int)(v * ca);
                using var p = RR(new RectangleF(gm + 12 * s, gm + selY + 2 * s, W - 24 * s, selH - 4 * s), 15 * s);
                using var hb = new LinearGradientBrush(new RectangleF(0, gm + selY, 1, selH), Color.FromArgb(al(70), 255, 255, 255), Color.FromArgb(al(34), 255, 255, 255), 90f);
                gb.FillPath(hb, p); using var hp = new Pen(Color.FromArgb(al(95), 255, 255, 255), 1); gb.DrawPath(hp, p);
            }
            if (ca >= 0.99f) gb.DrawImage(content, new Rectangle(gm, gm, W, hh), 0, 0, W, hh, GraphicsUnit.Pixel);
            else { using var ia = new ImageAttributes(); ia.SetColorMatrix(new ColorMatrix { Matrix33 = ca }); gb.DrawImage(content, new Rectangle(gm, gm, W, hh), 0, 0, W, hh, GraphicsUnit.Pixel, ia); }
        }
        GdiFlush();
        return new Size(bw, bh);
    }

    // kept for the test hook
    Bitmap Frame_(out int hh)
    {
        hh = Math.Max(2, (int)Math.Round(animH));
        var sz = RenderFrame();
        return fBmp.Clone(new Rectangle(0, 0, sz.Width, sz.Height), PixelFormat.Format32bppPArgb);
    }

    void DrawContent(Bitmap layer, int hh)
    {
        using var g = Graphics.FromImage(layer);
        g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit; g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        float s = S;
        using var fIn = new Font("Segoe UI", 22 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fT = new Font("Segoe UI Semibold", 16 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI", 12 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fK = new Font("Segoe UI", 11 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        var white = Brushes.White; using var dim = new SolidBrush(Color.FromArgb(170, 255, 255, 255)); using var faint = new SolidBrush(Color.FromArgb(125, 255, 255, 255));
        var sf = new StringFormat(StringFormatFlags.NoWrap) { Trimming = StringTrimming.EllipsisCharacter, LineAlignment = StringAlignment.Center };

        bool pillMode = askMode && PillMode;
        float fieldTop = askMode ? ComposerTop() : 0;                       // in a conversation the field sits at the bottom
        var fieldState = g.Save(); g.TranslateTransform(0, fieldTop);
        if (!pillMode)
        {
            if (askMode)
            {   // in a conversation the magnifier becomes the orb (Siri keeps all colour in the orb)
                DrawOrb(g, 38 * s, INPUT_H * s / 2, 12 * s, askMode && !askDone);
            }
            else
            using (var pen = new Pen(Color.FromArgb(215, 255, 255, 255), 2.4f * s) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                float cx = 38 * s, cy = INPUT_H * s / 2 - 2 * s, rr = 8.5f * s;
                g.DrawEllipse(pen, cx - rr, cy - rr, rr * 2, rr * 2); g.DrawLine(pen, cx + rr * .72f, cy + rr * .72f, cx + rr * 1.55f, cy + rr * 1.55f);
            }
            float tx = 70 * s, rightPad = 28 * s;
            if (!askMode && askHint) rightPad += DrawAskPill(g, s);
            var inRect = new RectangleF(tx, 0, W - tx - rightPad, INPUT_H * s);
            // the field: one typographic format for both measuring and drawing so caret/selection line up exactly
            var tf = (StringFormat)StringFormat.GenericTypographic.Clone();
            tf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces; tf.LineAlignment = StringAlignment.Center; tf.Trimming = StringTrimming.None;
            float X(int i) => i <= 0 ? 0 : g.MeasureString(q[..i], fIn, new PointF(0, 0), tf).Width;
            float caretX = X(cpos), fieldW = inRect.Width - 4 * s, fullX = X(q.Length);
            if (caretX - textScroll > fieldW) textScroll = caretX - fieldW;           // keep the caret in view
            if (caretX - textScroll < 0) textScroll = caretX;
            if (fullX - textScroll < fieldW) textScroll = Math.Max(0, fullX - fieldW);
            var oldClip = g.Clip; g.SetClip(inRect, CombineMode.Intersect);
            if (q.Length == 0) T(g, askMode ? (askDone ? "Ask a follow-up…" : "Claude is answering…") : "Search apps, files, tabs, the web… or ask a question", fIn, faint, inRect, tf);
            else
            {
                if (HasSel)
                {
                    var (a, b) = SelRange; float x0 = tx + X(a) - textScroll, x1 = tx + X(b) - textScroll;
                    using var selB = new SolidBrush(Color.FromArgb(110, 10, 132, 255));
                    using var sp = RR(new RectangleF(x0, 20 * s, Math.Max(1, x1 - x0), (INPUT_H - 40) * s), 4 * s); g.FillPath(selB, sp);
                }
                T(g, q, fIn, white, new RectangleF(tx - textScroll, 0, 99999, INPUT_H * s), tf);
            }
            if (caret && !HasSel)
            {
                float cxp = tx + caretX - textScroll + 0.5f * s;
                using var cp = new Pen(Color.FromArgb(235, 255, 255, 255), 2 * s); g.DrawLine(cp, cxp, 22 * s, cxp, (INPUT_H - 22) * s);
            }
            g.Clip = oldClip;
        }
        g.Restore(fieldState);

        if (askMode) DrawAsk(g, s);
        else if (items.Count > 0)
        {
            using var sep = new Pen(Color.FromArgb(46, 255, 255, 255), 1); g.DrawLine(sep, 20 * s, INPUT_H * s, W - 20 * s, INPUT_H * s);
            foreach (var le in Layout())
            {
                if (le.Hdr)
                {
                    using var hf = new Font("Segoe UI Semibold", 11.5f * s, FontStyle.Regular, GraphicsUnit.Pixel);
                    g.DrawString(Cat(items[le.Idx].K).ToUpperInvariant(), hf, faint, new RectangleF(28 * s, le.Y * s + 6 * s, W - 56 * s, le.H * s - 6 * s), sf);
                    continue;
                }
                var it = items[le.Idx]; float ry = le.Y * s + 2 * s, rh = ROW_H * s - 4 * s;
                float ix = 26 * s, isz = 30 * s, iy = ry + (rh - isz) / 2;
                var icon = it.K == Kind.App || it.K == Kind.File ? IconFor(it.Target.StartsWith("shell:") ? null : it.Target) : null;
                if (icon != null) g.DrawImage(icon, ix, iy, isz, isz);
                else
                {
                    string gl = it.K switch { Kind.Ask => "✦", Kind.Calc => "=", Kind.Web => "↗", Kind.Bookmark => "★", Kind.Window => "▢", Kind.File => "▤", _ => it.Title.Length > 0 ? it.Title.Substring(0, 1).ToUpper() : "?" };
                    Color tc = it.K switch { Kind.Ask => Color.FromArgb(255, 217, 119, 87), Kind.Calc => Color.FromArgb(255, 255, 159, 10), Kind.Web => Color.FromArgb(255, 10, 132, 255), Kind.Bookmark => Color.FromArgb(255, 255, 214, 10), Kind.Window => Color.FromArgb(255, 94, 92, 230), _ => Color.FromArgb(255, 99, 99, 110) };
                    using var p = RR(new RectangleF(ix, iy, isz, isz), 8 * s); using var tb = new SolidBrush(tc); g.FillPath(tb, p);
                    using var gf = new Font("Segoe UI Symbol", 15 * s, FontStyle.Bold, GraphicsUnit.Pixel); var cf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString(gl, gf, white, new RectangleF(ix, iy, isz, isz), cf);
                }
                float lx = ix + isz + 14 * s, rw = W - lx - 96 * s;
                T(g, it.Title, fT, white, new RectangleF(lx, ry + 2 * s, rw, rh * 0.52f), sf);
                if (!string.IsNullOrEmpty(it.Sub)) g.DrawString(it.Sub, fS, dim, new RectangleF(lx, ry + rh * 0.5f, rw, rh * 0.46f), sf);
                string kind = it.K switch { Kind.Ask => "Ask", Kind.App => "App", Kind.Window => "Switch to", Kind.Bookmark => "Bookmark", Kind.File => Directory.Exists(it.Target) ? "Folder" : "File", Kind.Calc => "Copy", _ => "Search" };
                var kf = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
                g.DrawString(kind, fK, faint, new RectangleF(W - 120 * s, ry, 100 * s, rh), kf);
            }
        }
    }

    void Frame()
    {
        if (snap == null) return;
        long r0 = Stopwatch.GetTimestamp(); var used = RenderFrame(); long r1 = Stopwatch.GetTimestamp(); tRen += r1 - r0; nRen++;
        IntPtr sdc = GetDC(IntPtr.Zero);
        int slide = (int)((1 - appear) * -14 * S);                                          // drifts down into place while fading in
        var dst = new PT { X = winX - G, Y = winY - G + slide }; var src = new PT(); var sz = new SZ { W = used.Width, H = used.Height };
        var bl = new BL { Op = 0, Flags = 0, Alpha = (byte)Math.Clamp((int)(appear * 255), 0, 255), Fmt = 1 };
        UpdateLayeredWindow(Handle, sdc, ref dst, ref sz, fDc, ref src, 0, ref bl, 2); tUlw += Stopwatch.GetTimestamp() - r1;
        ReleaseDC(IntPtr.Zero, sdc);
    }

    // test hook: render a query to a PNG composited over the captured backdrop
    public void TestRender(string query, string path)
    {
        Open(); q = query; Refresh_(); Thread.Sleep(1500); Application.DoEvents(); Merge();
        animH = targetH = CurH(); appear = 1; velH = 0; animW = W; velW = 0;
        var l = Layout(); foreach (var e in l) if (!e.Hdr && e.Idx == sel) { selY = e.Y * S; selH = ROW_H * S; }
        using var bmp = Frame_(out int hh); int mg = (int)(M * S);
        using var bg = new Bitmap(snapW, snapH, PixelFormat.Format32bppArgb);
        var bd = bg.LockBits(new Rectangle(0, 0, snapW, snapH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb); Marshal.Copy(snap, 0, bd.Scan0, snap.Length); bg.UnlockBits(bd);
        using (var g = Graphics.FromImage(bg)) g.DrawImage(bmp, mg - G, mg - G);
        bg.Save(path, ImageFormat.Png);
    }

    // ---------- input ----------
    // ---- text field: caret, selection, word jumps ----
    int cpos, anchor = -1; float textScroll;
    bool HasSel => anchor >= 0 && anchor != cpos;
    (int A, int B) SelRange => (Math.Min(anchor, cpos), Math.Max(anchor, cpos));
    int fieldVer;

    void Edit(string nq, int pos)
    {
        q = nq; cpos = Math.Clamp(pos, 0, q.Length); anchor = -1; caret = true; fieldVer++;
        if (askMode) { dirty = true; return; }           // in a conversation the field is the follow-up composer
        Refresh_();
    }
    void Insert(string t)
    {
        string nq = q; int p = cpos;
        if (HasSel) { var (a, b) = SelRange; nq = nq.Remove(a, b - a); p = a; }
        Edit(nq.Insert(p, t), p + t.Length);
    }
    void DeleteRange(int a, int b) { if (b > a) Edit(q.Remove(a, b - a), a); }
    void Move(int pos, bool extend)
    {
        if (extend) { if (anchor < 0) anchor = cpos; } else anchor = -1;
        cpos = Math.Clamp(pos, 0, q.Length); caret = true; fieldVer++; dirty = true;
    }
    int WordLeft(int p) { while (p > 0 && q[p - 1] == ' ') p--; while (p > 0 && q[p - 1] != ' ') p--; return p; }
    int WordRight(int p) { while (p < q.Length && q[p] != ' ') p++; while (p < q.Length && q[p] == ' ') p++; return p; }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (char.IsControl(e.KeyChar)) return;          // Backspace/Enter/etc. are handled in ProcessCmdKey
        e.Handled = true; Insert(e.KeyChar.ToString());
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys k)
    {
        bool shift = (k & Keys.Shift) != 0, ctrl = (k & Keys.Control) != 0;
        switch (k & Keys.KeyCode)
        {
            case Keys.Left:
                if (!shift && HasSel) Move(SelRange.A, false); else Move(ctrl ? WordLeft(cpos) : cpos - 1, shift); return true;
            case Keys.Right:
                if (!shift && HasSel) Move(SelRange.B, false); else Move(ctrl ? WordRight(cpos) : cpos + 1, shift); return true;
            case Keys.Home: Move(0, shift); return true;
            case Keys.End: Move(q.Length, shift); return true;
            case Keys.Back:
                if (askMode && q.Length == 0) { CancelAsk(); Refresh_(); return true; }   // Backspace on an empty composer leaves the conversation
                if (HasSel) { var (a, b) = SelRange; DeleteRange(a, b); }
                else if (cpos > 0) DeleteRange(ctrl ? WordLeft(cpos) : cpos - 1, cpos);
                return true;
            case Keys.Delete:
                if (HasSel) { var (a, b) = SelRange; DeleteRange(a, b); }
                else if (cpos < q.Length) DeleteRange(cpos, ctrl ? WordRight(cpos) : cpos + 1);
                return true;
            case Keys.A when ctrl: anchor = 0; cpos = q.Length; fieldVer++; dirty = true; return true;
            case Keys.C when ctrl:
                if (HasSel) { var (a, b) = SelRange; Clipboard.SetText(q[a..b]); }
                else if (askMode && askText.Length > 0) Clipboard.SetText(Display(askText));
                return true;
            case Keys.X when ctrl: if (HasSel) { var (a, b) = SelRange; Clipboard.SetText(q[a..b]); DeleteRange(a, b); } return true;
            case Keys.V when ctrl: if (Clipboard.ContainsText()) Insert(Clipboard.GetText().Replace("\r", " ").Replace("\n", " ")); return true;
            case Keys.Escape: Close_(); return true;
            case Keys.Down:
                if (askMode) { ScrollAsk(+60); return true; }
                if (items.Count > 0) { sel = (sel + 1) % items.Count; movedSel = true; dirty = true; } return true;
            case Keys.Up:
                if (askMode) { ScrollAsk(-60); return true; }
                if (items.Count > 0) { sel = (sel - 1 + items.Count) % items.Count; movedSel = true; dirty = true; } return true;
            case Keys.Tab: if (!askMode && items.Count > 0) { sel = (sel + (shift ? items.Count - 1 : 1)) % items.Count; movedSel = true; dirty = true; } return true;
            case Keys.Enter: if (askMode) { if (askDone && q.Trim().Length > 0) FollowUp(q.Trim()); return true; } if (askHint) { StartAsk(q); return true; } if (items.Count > 0) Launch(items[sel]); return true;
        }
        return base.ProcessCmdKey(ref msg, k);
    }
    int RowAt(int y) { y -= G; foreach (var le in Layout()) if (!le.Hdr && y >= le.Y * S && y < (le.Y + le.H) * S) return le.Idx; return -1; }
    protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (askMode) return; int i = RowAt(e.Y); if (i >= 0 && i != sel) { sel = i; movedSel = true; dirty = true; } }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); if (askMode) { AskClick(e.X, e.Y); return; } int i = RowAt(e.Y); if (i >= 0) Launch(items[i]); }

    // ---------- search ----------
    sealed class AppEntry { public string Name, Target; }
    List<AppEntry> apps = new();
    void LoadApps()
    {
        var list = new List<AppEntry>(); var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), Environment.GetFolderPath(Environment.SpecialFolder.Programs) })
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories))
                {
                    string n = Path.GetFileNameWithoutExtension(f);
                    if (n.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) || !seen.Add(n)) continue;
                    list.Add(new AppEntry { Name = n, Target = f });
                }
            }
            catch { }
        }
        apps = list;
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -Command \"Get-StartApps | ForEach-Object { $_.Name + [char]9 + $_.AppID }\"") { RedirectStandardOutput = true, CreateNoWindow = true, UseShellExecute = false, StandardOutputEncoding = Encoding.UTF8 };
            using var p = Process.Start(psi); string outp = p.StandardOutput.ReadToEnd(); p.WaitForExit(15000);
            foreach (var line in outp.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.TrimEnd('\r').Split('\t'); if (parts.Length < 2 || parts[0].Length == 0 || !seen.Add(parts[0])) continue;
                list.Add(new AppEntry { Name = parts[0], Target = "shell:AppsFolder\\" + parts[1] });
            }
            apps = list;
        }
        catch { }
    }

    List<(string Title, string Url)> bookmarks = new(); DateTime bmStamp;
    void LoadBookmarks()
    {
        try
        {
            string la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var files = new List<string>();
            foreach (var root in new[] { Path.Combine(la, "Google", "Chrome", "User Data"), Path.Combine(la, "Microsoft", "Edge", "User Data") })
                if (Directory.Exists(root)) foreach (var d in Directory.GetDirectories(root).Where(d => Path.GetFileName(d) == "Default" || Path.GetFileName(d).StartsWith("Profile "))) { var f = Path.Combine(d, "Bookmarks"); if (File.Exists(f)) files.Add(f); }
            var stamp = files.Count == 0 ? DateTime.MinValue : files.Max(File.GetLastWriteTimeUtc);
            if (stamp == bmStamp) return; bmStamp = stamp;
            var res = new List<(string, string)>(); var seenUrl = new HashSet<string>();
            void Walk(System.Text.Json.JsonElement e)
            {
                if (e.TryGetProperty("type", out var t) && t.GetString() == "url" && e.TryGetProperty("url", out var u) && e.TryGetProperty("name", out var nm)) { if (seenUrl.Add(u.GetString())) res.Add((nm.GetString(), u.GetString())); }
                if (e.TryGetProperty("children", out var ch)) foreach (var c in ch.EnumerateArray()) Walk(c);
            }
            foreach (var f in files) { using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f)); foreach (var r in doc.RootElement.GetProperty("roots").EnumerateObject()) if (r.Value.ValueKind == System.Text.Json.JsonValueKind.Object) Walk(r.Value); }
            bookmarks = res;
        }
        catch { }
    }

    static int Score(string name, string q)
    {
        if (name.Length == 0) return 0;
        string n = name.ToLowerInvariant(), s = q.ToLowerInvariant();
        if (n == s) return 120; if (n.StartsWith(s)) return 100;
        int idx = n.IndexOf(s); if (idx > 0) { char pc = n[idx - 1]; if (!char.IsLetterOrDigit(pc)) return 85; return 60; }
        int j = 0; foreach (char c in n) { if (j < s.Length && c == s[j]) j++; } return j == s.Length && s.Length >= 2 ? 25 : 0;
    }

    static string Calc(string expr)
    {
        string e = expr.Replace("×", "*").Replace("÷", "/").Replace(",", "").Trim();
        if (e.Length < 3 || !System.Text.RegularExpressions.Regex.IsMatch(e, @"^[\d\s\.\+\-\*/\(\)%]+$") || !System.Text.RegularExpressions.Regex.IsMatch(e, @"[\+\-\*/%]")) return null;
        try { var v = Convert.ToDouble(new System.Data.DataTable().Compute(e, null)); if (double.IsNaN(v) || double.IsInfinity(v)) return null; return Math.Round(v, 10).ToString("G12"); } catch { return null; }
    }

    void Refresh_()
    {
        sel = 0; movedSel = false; Interlocked.Increment(ref serial); files = new();
        string s = q.Trim(); var res = new List<Item>();
        askHint = s.Length > 0 && IsQuestion(s);
        if (askHint) { debounce?.Dispose(); sync = new(); Merge(); return; }   // Siri-style: a request collapses the results; Return asks Claude
        if (s.Length > 0)
        {
            var calc = Calc(s); if (calc != null) res.Add(new Item { K = Kind.Calc, Title = calc, Sub = s + " =", Target = calc, Score = 1000 });
            var ranked = new List<Item>();
            foreach (var a in apps) { int sc = Score(a.Name, s); if (sc > 0) ranked.Add(new Item { K = Kind.App, Title = a.Name, Sub = a.Target.StartsWith("shell:") ? "Application" : "Application", Target = a.Target, Score = sc + 12 }); }
            EnumWindows((h, l) =>
            {
                if (!IsWindowVisible(h) || h == Handle) return true;
                int ex = GetWindowLong(h, -20); if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;
                if (DwmGetWindowAttribute(h, 14, out int cl, 4) == 0 && cl != 0) return true;
                var t = new StringBuilder(256); GetWindowText(h, t, 256); if (t.Length == 0) return true;
                var c = new StringBuilder(64); GetClassName(h, c, 64); if (c.ToString() is "Progman" or "Shell_TrayWnd") return true;
                int sc = Score(t.ToString(), s); if (sc <= 0) return true;
                GetWindowThreadProcessId(h, out uint pid); string pn = ""; try { pn = Process.GetProcessById((int)pid).ProcessName; } catch { }
                ranked.Add(new Item { K = Kind.Window, Title = t.ToString(), Sub = "Open window · " + pn, H = h, Score = sc + 20 }); return true;
            }, IntPtr.Zero);
            LoadBookmarks();
            foreach (var b in bookmarks) { int sc = Math.Max(Score(b.Title, s), Score(b.Url, s) >= 60 ? 55 : 0); if (sc >= 50) ranked.Add(new Item { K = Kind.Bookmark, Title = b.Title, Sub = b.Url, Target = b.Url, Score = sc }); }
            res.AddRange(ranked.OrderByDescending(i => i.Score));
            res.Add(WebItem(s));
        }
        sync = res; Merge();
        debounce?.Dispose();
        if (s.Length >= 2) { int my = serial; debounce = new System.Threading.Timer(_ => SearchFiles(s, my), null, 140, Timeout.Infinite); }
    }

    static Item WebItem(string s)
    {
        bool url = !s.Contains(' ') && (s.StartsWith("http://") || s.StartsWith("https://") || System.Text.RegularExpressions.Regex.IsMatch(s, @"^[\w-]+(\.[\w-]+)+(/.*)?$"));
        if (url) { string u = s.StartsWith("http") ? s : "https://" + s; return new Item { K = Kind.Web, Title = "Open " + s, Sub = u, Target = u, Score = 0 }; }
        return new Item { K = Kind.Web, Title = "Search the web for “" + s + "”", Sub = "In your browser", Target = "https://www.google.com/search?q=" + Uri.EscapeDataString(s), Score = 0 };
    }

    void SearchFiles(string s, int my)
    {
        var found = new List<Item>();
        try
        {
            string esc = s.Replace("'", "''").Replace("[", "").Replace("%", "");
            Type ct = Type.GetTypeFromProgID("ADODB.Connection"), rt = Type.GetTypeFromProgID("ADODB.Recordset");
            dynamic conn = Activator.CreateInstance(ct); conn.Open("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
            dynamic rs = Activator.CreateInstance(rt);
            rs.Open($"SELECT TOP 60 System.ItemPathDisplay FROM SystemIndex WHERE System.ItemNameDisplay LIKE '%{esc}%' AND System.ItemPathDisplay NOT LIKE '%\\node_modules\\%' AND System.ItemPathDisplay NOT LIKE '%\\AppData\\%' AND System.ItemPathDisplay NOT LIKE '%\\.git\\%' AND System.ItemPathDisplay NOT LIKE '%\\obj\\%' AND System.ItemPathDisplay NOT LIKE '%\\.vscode\\%' AND System.ItemPathDisplay NOT LIKE '%\\.nuget\\%' AND System.ItemPathDisplay NOT LIKE '%\\.cargo\\%' ORDER BY System.DateModified DESC", conn);
            while (!rs.EOF && serial == my)
            {
                string p = rs.Fields[0].Value as string; rs.MoveNext();
                if (string.IsNullOrEmpty(p)) continue;
                string name = Path.GetFileName(p); if (name.Length == 0) name = p;
                int sc = Score(name, s); if (sc <= 0) sc = 10;
                found.Add(new Item { K = Kind.File, Title = name, Sub = Path.GetDirectoryName(p) ?? p, Target = p, Score = sc });
            }
            rs.Close(); conn.Close();
        }
        catch (Exception ex) { try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "lgt-spot.log"), ex.ToString()); } catch { } }
        if (serial != my) return;
        files = found.OrderByDescending(i => i.Score).Take(4).ToList();
        try { BeginInvoke(new Action(() => { if (serial == my && Visible) Merge(); })); } catch { }
    }

    void Merge()
    {
        if (askMode) return;                      // a late file-search result must not replace the answer view
        // group by category, cap each group, then trim to MAX_ROWS (Calculator and Web always kept)
        var g = new Dictionary<Kind, List<Item>>
        {
            [Kind.Ask] = sync.Where(i => i.K == Kind.Ask).ToList(),
            [Kind.Calc] = sync.Where(i => i.K == Kind.Calc).ToList(),
            [Kind.App] = sync.Where(i => i.K == Kind.App).Take(3).ToList(),
            [Kind.Window] = sync.Where(i => i.K == Kind.Window).Take(2).ToList(),
            [Kind.File] = files.Take(3).ToList(),
            [Kind.Bookmark] = sync.Where(i => i.K == Kind.Bookmark).Take(2).ToList(),
            [Kind.Web] = sync.Where(i => i.K == Kind.Web).ToList(),
        };
        while (g.Values.Sum(v => v.Count) > MAX_ROWS)
        {
            var trim = new[] { Kind.Bookmark, Kind.File, Kind.Window, Kind.App }.Where(k => g[k].Count > 0).OrderByDescending(k => g[k].Count).FirstOrDefault();
            if (g[trim].Count == 0) break; g[trim].RemoveAt(g[trim].Count - 1);
        }
        var list = new List<Item>();
        foreach (var k in new[] { Kind.Ask, Kind.Calc, Kind.App, Kind.Window, Kind.File, Kind.Bookmark, Kind.Web }) list.AddRange(g[k]);
        string curTarget = movedSel && sel < items.Count ? items[sel].Target : null;
        items = list; itemsVer++;
        if (curTarget != null) { int i = items.FindIndex(x => x.Target == curTarget); sel = i >= 0 ? i : 0; } else sel = 0;
        Render();
    }

    void Launch(Item it)
    {
        if (FpsLog != null) File.AppendAllText(FpsLog, $"LAUNCH {DateTime.Now:HH:mm:ss.fff} kind={it.K} title={it.Title} sel={sel} n={items.Count} kinds={string.Join(",", items.Select(x => x.K))}" + Environment.NewLine);
        if (it.K == Kind.Ask) { StartAsk(it.Target); return; }
        Close_();
        try
        {
            switch (it.K)
            {
                case Kind.App: if (it.Target.StartsWith("shell:")) Process.Start(new ProcessStartInfo("explorer.exe", it.Target)); else Process.Start(new ProcessStartInfo(it.Target) { UseShellExecute = true }); break;
                case Kind.Window: if (IsIconic(it.H)) ShowWindow(it.H, 9); keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero); SetForegroundWindow(it.H); break;
                case Kind.Calc: Clipboard.SetText(it.Target); break;
                case Kind.File: Process.Start(new ProcessStartInfo(it.Target) { UseShellExecute = true }); break;
                default: OpenUrl(it.Target); break;                                   // web search + bookmarks -> Opera Neon
            }
        }
        catch { }
    }
}
