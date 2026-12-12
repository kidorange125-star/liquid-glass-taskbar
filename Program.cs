using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// Liquid Glass taskbar: makes the Win11 taskbar fully transparent (wallpaper shows through)
// and draws a click-through, capture-excluded overlay that REFRACTS whatever is behind the
// taskbar rim (lens displacement + chromatic dispersion + specular edge light).
static class P
{
    const int MARGIN = 3, RIM = 9, PAD = 72;   // pill inset, lens thickness, capture padding above bar
    const double RADIUS_SCALE = 0.42;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct ACCENT { public int State, Flags, Color, Anim; }
    [StructLayout(LayoutKind.Sequential)] struct WCAD { public int Attr; public IntPtr Data; public int Size; }
    [StructLayout(LayoutKind.Sequential)] struct PT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SZ { public int W, H; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Fmt; }

    [DllImport("user32")] static extern IntPtr FindWindow(string c, string t);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32")] static extern int SetWindowCompositionAttribute(IntPtr h, ref WCAD d);
    [DllImport("user32")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    [DllImport("user32")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref PT pDst, ref SZ sz, IntPtr src, ref PT pSrc, int key, ref BLEND b, int flags);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint f);
    [DllImport("gdi32")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32")] static extern bool BitBlt(IntPtr d, int x, int y, int w, int h, IntPtr s, int sx, int sy, int rop);
    [DllImport("gdi32")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bi, uint u, out IntPtr bits, IntPtr sec, uint off);
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFO { public int Size, W, H; public short Planes, Bpp; public int Comp, ImgSize, XPpm, YPpm, ClrUsed, ClrImp; }

    class Overlay : Form
    {
        protected override CreateParams CreateParams { get { var c = base.CreateParams; c.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x08000000 | 0x8; c.Style = unchecked((int)0x80000000); return c; } }
        protected override bool ShowWithoutActivation => true;
    }

    static void SetAccent(IntPtr tray, int state)
    {
        var a = new ACCENT { State = state, Flags = 2, Color = 0x00000000 };
        IntPtr p = Marshal.AllocHGlobal(Marshal.SizeOf<ACCENT>());
        Marshal.StructureToPtr(a, p, false);
        var d = new WCAD { Attr = 19, Data = p, Size = Marshal.SizeOf<ACCENT>() };
        SetWindowCompositionAttribute(tray, ref d);
        Marshal.FreeHGlobal(p);
    }

    static void ApplyAll(int state)
    {
        SetAccent(FindWindow("Shell_TrayWnd", null), state);
        IntPtr sec = IntPtr.Zero;
        while ((sec = FindWindowEx(IntPtr.Zero, sec, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero) SetAccent(sec, state);
    }
    [DllImport("user32")] static extern IntPtr FindWindowEx(IntPtr p, IntPtr a, string c, string t);

    [DllImport("user32")] static extern bool GetCursorPos(out PT p);

    // ---- rounded corners for maximized / fullscreen windows ----------------------------------
    const int CORNER = 16;   // physical px
    [DllImport("user32")] static extern bool EnumWindows(EnumCb cb, IntPtr l);
    delegate bool EnumCb(IntPtr h, IntPtr l);
    [DllImport("user32")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32")] static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32")] static extern IntPtr MonitorFromWindow(IntPtr h, uint f);
    [DllImport("user32")] static extern bool GetMonitorInfo(IntPtr m, ref MONINFO mi);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int v, int size);
    [DllImport("gdi32")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
    [StructLayout(LayoutKind.Sequential)] struct MONINFO { public int Size; public RECT Mon, Work; public int Flags; }
    static readonly System.Collections.Generic.Dictionary<IntPtr, long> rounded = new();
    static readonly string[] SkipClasses = { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow" };

    [DllImport("user32")] static extern int GetWindowRgn(IntPtr h, IntPtr rgn);

    // clears leftover regions from a previous run (killed process) on windows that are no longer maximized
    static void Sweep()
    {
        IntPtr tmp = CreateRoundRectRgn(0, 0, 1, 1, 0, 0);
        EnumWindows((h, l) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (GetWindowRgn(h, tmp) == 3)               // rounded clips left behind by the earlier version
            {
                var sb = new System.Text.StringBuilder(64); GetClassName(h, sb, 64);
                if (Array.IndexOf(SkipClasses, sb.ToString()) < 0 && GetWindowRect(h, out RECT wr))
                {
                    var mi = new MONINFO { Size = Marshal.SizeOf<MONINFO>() };
                    GetMonitorInfo(MonitorFromWindow(h, 2), ref mi);
                    // only regions we could have made: a rounded clip whose box spans the window edge to edge
                    if (DwmGetWindowAttribute(h, 9, out RECT vb, Marshal.SizeOf<RECT>()) == 0) SetWindowRgn(h, IntPtr.Zero, true);
                }
            }
            return true;
        }, IntPtr.Zero);
        DeleteObject(tmp);
    }

    static void Corners(IntPtr self, bool restoreAll)
    {
        int[] top = null;
        if (restoreAll) { UpdateCaps(null); return; }
        EnumWindows((h, l) =>
        {
            if (h == self || !IsWindowVisible(h) || IsIconic(h)) return true;
            int style = GetWindowLong(h, -16), ex = GetWindowLong(h, -20);
            if ((ex & 0x80) != 0 && (ex & 0x40000) == 0) return true;            // tool windows
            if (DwmGetWindowAttribute(h, 14, out int cloaked, 4) == 0 && cloaked != 0) return true;
            var sb = new System.Text.StringBuilder(64); GetClassName(h, sb, 64);
            if (Array.IndexOf(SkipClasses, sb.ToString()) >= 0) return true;
            if (!GetWindowRect(h, out RECT wr)) return true;
            var mi = new MONINFO { Size = Marshal.SizeOf<MONINFO>() };
            GetMonitorInfo(MonitorFromWindow(h, 2), ref mi);
            bool full = wr.L <= mi.Mon.L && wr.T <= mi.Mon.T && wr.R >= mi.Mon.R && wr.B >= mi.Mon.B && (style & 0x40000) != 0;   // borderless-fullscreen with a frame style (browser F11 etc)
            if (!IsZoomed(h) && !full) return true;
            if (DwmGetWindowAttribute(h, 9, out RECT vb, Marshal.SizeOf<RECT>()) != 0) return true;   // visible frame
            if (top != null || mi.Mon.L != 0 || mi.Mon.T != 0) return true;          // front-most maximized window on the primary monitor only
            top = new[] { Math.Max(vb.L, mi.Mon.L), Math.Max(vb.T, mi.Mon.T), Math.Min(vb.R, mi.Mon.R), Math.Min(vb.B, mi.Mon.B), mi.Mon.R - mi.Mon.L, mi.Mon.B - mi.Mon.T };
            return true;
        }, IntPtr.Zero);
        UpdateCaps(top);
    }

    // ---- wallpaper-filled corner caps: smooth rounded corners that reveal the real wallpaper -----------
    static Overlay[] caps; static byte[] wall; static int wallW, wallH; static string wallStamp = ""; static string lastCapKey = "";
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool SystemParametersInfo(int a, int b, System.Text.StringBuilder s, int f);

    static void LoadWallpaper(int W, int H)
    {
        var sb = new System.Text.StringBuilder(520); SystemParametersInfo(0x73, 520, sb, 0);
        string path = sb.ToString();
        if (!System.IO.File.Exists(path)) { wall = null; return; }
        string style = "";
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop")) style = (k?.GetValue("WallpaperStyle") as string ?? "10") + "/" + (k?.GetValue("TileWallpaper") as string ?? "0");
        string stamp = path + "|" + System.IO.File.GetLastWriteTimeUtc(path).Ticks + "|" + style + "|" + W + "x" + H;
        if (stamp == wallStamp) return;
        wallStamp = stamp; lastCapKey = "";
        using var img = new Bitmap(path);
        using var bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Black);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            string st = style.Split('/')[0];
            float sx = (float)W / img.Width, sy = (float)H / img.Height;
            if (st == "2") g.DrawImage(img, 0, 0, W, H);                                         // stretch
            else if (st == "6") { float s = Math.Min(sx, sy); g.DrawImage(img, (W - img.Width * s) / 2, (H - img.Height * s) / 2, img.Width * s, img.Height * s); }   // fit
            else if (st == "0" && style.EndsWith("/0")) g.DrawImage(img, (W - img.Width) / 2, (H - img.Height) / 2, img.Width, img.Height);                        // centre
            else { float s = Math.Max(sx, sy); g.DrawImage(img, (W - img.Width * s) / 2, (H - img.Height * s) / 2, img.Width * s, img.Height * s); }                // fill (default)
        }
        var bd = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        wall = new byte[W * H * 4]; Marshal.Copy(bd.Scan0, wall, 0, wall.Length); bmp.UnlockBits(bd);
        wallW = W; wallH = H;
    }

    static void UpdateCaps(int[] top)
    {
        if (caps == null)
        {
            caps = new Overlay[4];
            for (int i = 0; i < 4; i++)
            {
                caps[i] = new Overlay(); caps[i].StartPosition = FormStartPosition.Manual; caps[i].Location = new Point(-100, -100); caps[i].Size = new Size(CORNER, CORNER);
                caps[i].Show(); if (!CapsVisible) SetWindowDisplayAffinity(caps[i].Handle, 0x11);
                SetWindowPos(caps[i].Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0080);   // hidden until needed
            }
        }
        if (top == null) { foreach (var c in caps) SetWindowPos(c.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0080); lastCapKey = ""; return; }
        LoadWallpaper(top[4], top[5]);
        if (wall == null) return;
        int R = CORNER;
        string key = top[0] + "," + top[1] + "," + top[2] + "," + top[3] + wallStamp;
        int[] xs = { top[0], top[2] - R, top[0], top[2] - R }, ys = { top[1], top[1], top[3] - R, top[3] - R };
        for (int i = 0; i < 4; i++)
        {
            if (key != lastCapKey)
            {
                IntPtr sdc = GetDC(IntPtr.Zero);
                IntPtr mdc = CreateCompatibleDC(sdc);
                var bi = new BITMAPINFO { Size = 40, W = R, H = -R, Planes = 1, Bpp = 32 };
                IntPtr dibc = CreateDIBSection(sdc, ref bi, 0, out IntPtr pb, IntPtr.Zero, 0);
                IntPtr old = SelectObject(mdc, dibc);
                var px = new byte[R * R * 4];
                float cx = (i & 1) == 0 ? R : 0, cy = (i & 2) == 0 ? R : 0;   // circle centre, local coords
                for (int y = 0; y < R; y++)
                for (int x = 0; x < R; x++)
                {
                    float dx = x + .5f - cx, dy = y + .5f - cy;
                    float cov = Math.Clamp(R - MathF.Sqrt(dx * dx + dy * dy) + 0.5f, 0, 1);   // 1 = inside the rounded window
                    float a = 1 - cov;
                    if (a <= 0) continue;
                    int wx = Math.Clamp(xs[i] + x, 0, wallW - 1), wy = Math.Clamp(ys[i] + y, 0, wallH - 1);
                    int q = (wy * wallW + wx) * 4, o = (y * R + x) * 4;
                    px[o] = (byte)(wall[q] * a); px[o + 1] = (byte)(wall[q + 1] * a); px[o + 2] = (byte)(wall[q + 2] * a); px[o + 3] = (byte)(255 * a);
                }
                Marshal.Copy(px, 0, pb, px.Length);
                SetWindowPos(caps[i].Handle, new IntPtr(-1), xs[i], ys[i], R, R, 0x0010 | 0x0040);
                var dst = new PT { X = xs[i], Y = ys[i] }; var src = new PT(); var sz = new SZ { W = R, H = R };
                var bl = new BLEND { Op = 0, Flags = 0, Alpha = 255, Fmt = 1 };
                UpdateLayeredWindow(caps[i].Handle, sdc, ref dst, ref sz, mdc, ref src, 0, ref bl, 2);
                SelectObject(mdc, old); DeleteObject(dibc); DeleteDC(mdc); ReleaseDC(IntPtr.Zero, sdc);
            }
            SetWindowPos(caps[i].Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);   // show + stay above the window
        }
        lastCapKey = key;
    }

    // ---- dock-style magnification -------------------------------------------------------
    const float ICON = 40f, MAXZOOM = 2.2f, SIGMA = 62f;
    static volatile float[] icons = new float[0];   // x,y centre pairs in screen px
    static float[] zoom = new float[0], shift = new float[0];

    static void ScanIcons(IntPtr tray)
    {
        try
        {
            var root = System.Windows.Automation.AutomationElement.FromHandle(tray);
            var all = root.FindAll(System.Windows.Automation.TreeScope.Descendants, System.Windows.Automation.Condition.TrueCondition);
            var list = new System.Collections.Generic.List<float>();
            foreach (System.Windows.Automation.AutomationElement e in all)
            {
                var c = e.Current;
                string cls = c.ClassName ?? "";
                bool ok = cls.StartsWith("Taskbar.TaskListButton") || c.Name == "Start" || c.Name == "Task View";
                var r = c.BoundingRectangle;
                if (!ok || r.IsEmpty || r.Width > 90) continue;
                list.Add((float)(r.X + r.Width / 2)); list.Add((float)(r.Y + r.Height / 2));
            }
            icons = list.ToArray();
        }
        catch { }
    }

    // backdrop colour at (x,y): smooth blend of the bar pixels 32px left/right of the icon centre on the same row
    static void BackdropAt(int tw, int H, int cx, int x, int y, out float bB, out float bG, out float bR)
    {
        int sr = Math.Clamp(y, 0, H - 1);
        int xl = Math.Clamp(cx - 32, 0, tw - 1), xr = Math.Clamp(cx + 32, 0, tw - 1);
        float u = Math.Clamp((x - cx) / 64f + 0.5f, 0, 1);
        int ql = (sr * tw + xl) * 4, qr = (sr * tw + xr) * 4;
        bB = shot[ql] + (shot[qr] - shot[ql]) * u; bG = shot[ql + 1] + (shot[qr + 1] - shot[ql + 1]) * u; bR = shot[ql + 2] + (shot[qr + 2] - shot[ql + 2]) * u;
    }

    static void DrawZoom(int tw, int H, int left, int top, int th)
    {
        GetCursorPos(out PT m);
        int n = icons.Length / 2;
        if (zoom.Length != n) { zoom = new float[n]; Array.Fill(zoom, 1f); }
        bool active = m.Y >= top + PAD - 40 && m.Y <= top + H && m.X >= left && m.X <= left + tw;
        for (int k = 0; k < n; k++)
        {
            float d = m.X - icons[k * 2];
            float target = active ? 1f + (MAXZOOM - 1f) * MathF.Exp(-(d * d) / (2 * SIGMA * SIGMA)) : 1f;
            zoom[k] += (target - zoom[k]) * 0.3f;
        }
        // dock spread (macOS): each icon's growth pushes its neighbours apart. M = cumulative growth up to an icon's
        // centre; shifting every icon by M - M(cursor) keeps the icon under the cursor in place and guarantees
        // neighbours never overlap (their centres move apart by half their combined growth).
        var byX = new int[n]; for (int k = 0; k < n; k++) byX[k] = k;
        Array.Sort(byX, (a, b) => icons[a * 2].CompareTo(icons[b * 2]));
        var M = new float[n]; float acc = 0;
        for (int r = 0; r < n; r++) { int k = byX[r]; float e = (zoom[k] - 1f) * ICON * 1.15f; M[k] = acc + e / 2; acc += e; }
        float mc;                                                         // M interpolated at the cursor
        if (n == 0) mc = 0;
        else if (m.X <= icons[byX[0] * 2]) mc = M[byX[0]];
        else if (m.X >= icons[byX[n - 1] * 2]) mc = M[byX[n - 1]];
        else
        {
            int r = 0; while (r < n - 2 && icons[byX[r + 1] * 2] < m.X) r++;
            int a0 = byX[r], b0 = byX[r + 1]; float t = (m.X - icons[a0 * 2]) / Math.Max(1f, icons[b0 * 2] - icons[a0 * 2]);
            mc = M[a0] + (M[b0] - M[a0]) * Math.Clamp(t, 0, 1);
        }
        if (shift.Length != n) shift = new float[n];
        var order = new System.Collections.Generic.List<int>();
        for (int k = 0; k < n; k++)
        {
            shift[k] = M[k] - mc;
            if (zoom[k] > 1.01f || Math.Abs(shift[k]) > 0.5f) order.Add(k);   // moved icons are redrawn too
        }
        order.Sort((a, b) => zoom[a].CompareTo(zoom[b]));
        // 1) hide each small original ONLY where its own artwork is (icon-shaped patch of local backdrop colour)
        const int R0 = 19, N0 = 2 * R0 + 1;
        var km = new float[N0 * N0];
        foreach (int k in order)
        {
            int cx0 = (int)(icons[k * 2] - left), cy0 = (int)(icons[k * 2 + 1] - top);
            for (int j = 0; j < N0; j++)
            for (int i = 0; i < N0; i++)
            {
                int x = cx0 - R0 + i, y = cy0 - R0 + j;
                km[j * N0 + i] = 0;
                if (x < 0 || y < 0 || x >= tw || y >= H) continue;
                BackdropAt(tw, H, cx0, x, y, out float bB, out float bG, out float bR);
                int q = (y * tw + x) * 4;
                float dd = Math.Max(Math.Abs(shot[q] - bB), Math.Max(Math.Abs(shot[q + 1] - bG), Math.Abs(shot[q + 2] - bR)));
                km[j * N0 + i] = Smooth(20f, 46f, dd);
            }
            for (int j = 0; j < N0; j++)
            for (int i = 0; i < N0; i++)
            {
                float a = 0;                                           // dilate by 2px so no fringe survives
                for (int dj = -2; dj <= 2; dj++) for (int di = -2; di <= 2; di++)
                { int jj = j + dj, ii = i + di; if (jj >= 0 && ii >= 0 && jj < N0 && ii < N0) a = Math.Max(a, km[jj * N0 + ii]); }
                if (a <= 0) continue;
                int x = cx0 - R0 + i, y = cy0 - R0 + j;
                if (x < 0 || y < 0 || x >= tw || y >= H) continue;
                BackdropAt(tw, H, cx0, x, y, out float bB, out float bG, out float bR);
                int o = (y * tw + x) * 4; float inv = 1 - a;
                outBuf[o] = (byte)(bB * a + outBuf[o] * inv); outBuf[o + 1] = (byte)(bG * a + outBuf[o + 1] * inv);
                outBuf[o + 2] = (byte)(bR * a + outBuf[o + 2] * inv); outBuf[o + 3] = (byte)(255 * a + outBuf[o + 3] * inv);
            }
        }
        // 2) draw the magnified icons themselves: transparent everywhere except the artwork
        foreach (int k in order)
        {
            float s = zoom[k];
            float lx = icons[k * 2] - left, ly = icons[k * 2 + 1] - top;
            float D = ICON * s, dcx = lx + shift[k], dcy = ly + 22 - D / 2;   // bottom edge pinned just below the original glyph: grows upward only
            float rad = D * 0.26f;
            int x0 = Math.Max(0, (int)(dcx - D / 2) - 2), x1 = Math.Min(tw - 1, (int)(dcx + D / 2) + 2);
            int y0 = Math.Max(0, (int)(dcy - D / 2) - 2), y1 = Math.Min(H - 1, (int)(dcy + D / 2) + 2);
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                float px = x + .5f - dcx, py = y + .5f - dcy, h = D / 2;
                float qx = Math.Abs(px) - (h - rad), qy = Math.Abs(py) - (h - rad);
                float sd = MathF.Sqrt(Math.Max(qx, 0) * Math.Max(qx, 0) + Math.Max(qy, 0) * Math.Max(qy, 0)) + Math.Min(Math.Max(qx, qy), 0) - rad;
                float cov = 1 - Smooth(-2.5f, 0.5f, sd);
                if (cov <= 0) continue;
                float sx = lx + px / s - .5f, sy = ly + py / s - .5f;     // bilinear from the live capture
                int ix = (int)MathF.Floor(sx), iy = (int)MathF.Floor(sy);
                float fx = sx - ix, fy = sy - iy;
                float b = 0, g = 0, r2 = 0;
                for (int j = 0; j < 4; j++)
                {
                    int xx = Math.Clamp(ix + (j & 1), 0, tw - 1), yy = Math.Clamp(iy + (j >> 1), 0, H - 1);
                    float wgt = ((j & 1) == 0 ? 1 - fx : fx) * ((j >> 1) == 0 ? 1 - fy : fy);
                    int q = (yy * tw + xx) * 4; b += shot[q] * wgt; g += shot[q + 1] * wgt; r2 += shot[q + 2] * wgt;
                }
                // separate icon from its backdrop: backdrop = smooth blend of the bar pixels either side of the icon
                BackdropAt(tw, H, (int)lx, (int)MathF.Round(sx), (int)MathF.Round(sy), out float bgB, out float bgG, out float bgR);
                float dist = Math.Max(Math.Abs(b - bgB), Math.Max(Math.Abs(g - bgG), Math.Abs(r2 - bgR)));
                float key = Smooth(20f, 46f, dist);                         // 1 = icon pixel, 0 = backdrop
                float a = key * cov;
                // un-mix the backdrop from edge pixels so the icon edge doesn't carry a halo of bar colour
                float cB = key > 0.01f ? Math.Clamp(bgB + (b - bgB) / key, 0, 255) : b, cG = key > 0.01f ? Math.Clamp(bgG + (g - bgG) / key, 0, 255) : g, cR = key > 0.01f ? Math.Clamp(bgR + (r2 - bgR) / key, 0, 255) : r2;
                int o = (y * tw + x) * 4;
                float inv = 1 - a;
                outBuf[o] = (byte)(cB * a + outBuf[o] * inv); outBuf[o + 1] = (byte)(cG * a + outBuf[o + 1] * inv);
                outBuf[o + 2] = (byte)(cR * a + outBuf[o + 2] * inv); outBuf[o + 3] = (byte)(255 * a + outBuf[o + 3] * inv);
            }
        }
    }

    static IntPtr memDc, dib, bits; static int bw, bh, curX, curY;
    static byte[] shot, outBuf; static bool logged; static bool Dump, CapsVisible; static int dumpFrames;

    static void Alloc(int w, int h)
    {
        if (dib != IntPtr.Zero) { DeleteObject(dib); DeleteDC(memDc); }
        IntPtr sdc = GetDC(IntPtr.Zero);
        memDc = CreateCompatibleDC(sdc);
        var bi = new BITMAPINFO { Size = 40, W = w, H = -h, Planes = 1, Bpp = 32 };
        dib = CreateDIBSection(sdc, ref bi, 0, out bits, IntPtr.Zero, 0);
        SelectObject(memDc, dib);
        ReleaseDC(IntPtr.Zero, sdc);
        bw = w; bh = h; shot = new byte[w * h * 4]; outBuf = new byte[w * h * 4];
    }

    static float Smooth(float a, float b, float x) { float t = Math.Clamp((x - a) / (b - a), 0, 1); return t * t * (3 - 2 * t); }

    // returns signed distance to the pill (negative inside) and outward normal
    static float Sdf(float px, float py, float cx, float cy, float hx, float hy, float r, out float nx, out float ny)
    {
        float qx = Math.Abs(px - cx) - (hx - r), qy = Math.Abs(py - cy) - (hy - r);
        float ox = Math.Max(qx, 0), oy = Math.Max(qy, 0);
        float len = MathF.Sqrt(ox * ox + oy * oy);
        float sd = len + Math.Min(Math.Max(qx, qy), 0) - r;
        float sx = px >= cx ? 1 : -1, sy = py >= cy ? 1 : -1;
        if (len > 0) { nx = sx * ox / len; ny = sy * oy / len; }
        else if (qx > qy) { nx = sx; ny = 0; } else { nx = 0; ny = sy; }
        return sd;
    }

    static unsafe void Frame(Overlay f, IntPtr tray)
    {
        if (!GetWindowRect(tray, out RECT tr)) return;
        int tw = tr.R - tr.L, th = tr.B - tr.T;
        if (tw <= 0 || th <= 0) return;
        int top = tr.T - PAD, H = th + PAD;
        if (tw != bw || H != bh) Alloc(tw, H);
        if (curX != tr.L || curY != top || f.Width != tw || f.Height != H)
        { SetWindowPos(f.Handle, new IntPtr(-1), tr.L, top, tw, H, 0x0010 | 0x0040); curX = tr.L; curY = top; }

        IntPtr sdc = GetDC(IntPtr.Zero);
        BitBlt(memDc, 0, 0, tw, H, sdc, tr.L, top, 0x00CC0020);
        ReleaseDC(IntPtr.Zero, sdc);
        Marshal.Copy(bits, shot, 0, shot.Length);
        Array.Clear(outBuf, 0, outBuf.Length);
        bool fullscreen = ForegroundIsFullscreen();
        if (Glass && !fullscreen)
        {

        float hx = (tw - 2 * MARGIN) / 2f, hy = (th - 2 * MARGIN) / 2f;
        float cx = tw / 2f, cy = PAD + th / 2f;
        float r = (float)(hy * 2 * RADIUS_SCALE);
        float ext = RIM + 2;
        for (int y = PAD + MARGIN - 2; y < H - MARGIN + 2; y++)
        for (int x = MARGIN - 2; x < tw - MARGIN + 2; x++)
        {
            float sd = Sdf(x + .5f, y + .5f, cx, cy, hx, hy, r, out float nx, out float ny);
            float depth = -sd;
            if (depth < -1f || depth > RIM) continue;
            float t = Math.Clamp(depth / RIM, 0, 1);
            float lens = (1 - t); lens *= lens;                    // strongest at the rim
            float off = 9f * lens;
            int i = (y * tw + x) * 4;
            float cov = Smooth(-1f, 0.8f, depth);                  // antialiased outer edge
            float fade = 1 - Smooth(0.15f, 0.9f, t);               // centre stays clear
            float a = cov * fade * 0.8f;                           // never fully opaque: icons stay readable
            if (a <= 0) continue;
            float rr = 0, gg = 0, bb = 0;
            for (int ch = 0; ch < 3; ch++)                         // chromatic dispersion
            {
                float k = off * (1f + (ch - 1) * 0.12f);
                int sx = Math.Clamp((int)(x + .5f + nx * k), 0, tw - 1);
                int sy = Math.Clamp((int)(y + .5f + ny * k), 0, H - 1);
                float v = shot[(sy * tw + sx) * 4 + (2 - ch)];     // ch0=R(idx2), ch1=G, ch2=B(idx0)
                if (ch == 0) rr = v; else if (ch == 1) gg = v; else bb = v;
            }
            // glass body tint + specular: light from top-left, soft rim glow all round
            float spec = 0.55f * MathF.Pow(1 - t, 3) * Math.Clamp(-ny * 0.9f - nx * 0.35f + 0.25f, 0, 1.2f);
            float edge = 0.18f * MathF.Pow(1 - t, 6);
            float lift = 0.06f * (1 - t) + spec + edge;
            rr = rr + (255 - rr) * lift; gg = gg + (255 - gg) * lift; bb = bb + (255 - bb) * lift;
            outBuf[i + 0] = (byte)(bb * a); outBuf[i + 1] = (byte)(gg * a); outBuf[i + 2] = (byte)(rr * a); outBuf[i + 3] = (byte)(255 * a);
        }
        // faint frosted body so the glass reads as a surface even in the clear centre
        for (int y = PAD + MARGIN; y < H - MARGIN; y++)
        for (int x = MARGIN; x < tw - MARGIN; x++)
        {
            int i = (y * tw + x) * 4;
            if (outBuf[i + 3] != 0) continue;
            float sd = Sdf(x + .5f, y + .5f, cx, cy, hx, hy, r, out _, out _);
            if (sd > -RIM * 0.6f) continue;
            byte w = 3;
            outBuf[i] = w; outBuf[i + 1] = w; outBuf[i + 2] = w; outBuf[i + 3] = w;
        }
        }
        if (Dock && !fullscreen) DrawZoom(tw, H, tr.L, top, th);
        if (Dump && ++dumpFrames == 40)
        {
            using var bmp = new Bitmap(tw, H, PixelFormat.Format32bppArgb);
            var bd = bmp.LockBits(new Rectangle(0, 0, tw, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            var comp = new byte[outBuf.Length];
            for (int q = 0; q < comp.Length; q += 4)
            {
                float inv = 1 - outBuf[q + 3] / 255f;
                for (int c = 0; c < 3; c++) comp[q + c] = (byte)Math.Min(255, outBuf[q + c] + shot[q + c] * inv);
                comp[q + 3] = 255;
            }
            Marshal.Copy(comp, 0, bd.Scan0, comp.Length); bmp.UnlockBits(bd);
            bmp.Save(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lgt-dump.png"));
            Environment.Exit(0);
        }
        Marshal.Copy(outBuf, 0, bits, outBuf.Length);
        var dst = new PT { X = curX, Y = curY }; var src = new PT(); var sz = new SZ { W = tw, H = H };
        var bl = new BLEND { Op = 0, Flags = 0, Alpha = 255, Fmt = 1 };
        IntPtr sdc2 = GetDC(IntPtr.Zero);
        bool ok = UpdateLayeredWindow(f.Handle, sdc2, ref dst, ref sz, memDc, ref src, 0, ref bl, 2);
        if (!ok && !logged) { logged = true; System.IO.File.WriteAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "lgt.log"), "ULW failed " + Marshal.GetLastWin32Error()); }
        ReleaseDC(IntPtr.Zero, sdc2);
        SetWindowPos(f.Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);   // keep above the taskbar
    }

    // ---- feature switches: %LOCALAPPDATA%\LiquidGlassTaskbar\features.ini (lines like "glass=off") ----
    static bool Glass = Feature("glass"), Dock = Feature("dock"), Corners_ = Feature("corners");
    static bool Feature(string name)
    {
        try
        {
            string ini = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidGlassTaskbar", "features.ini");
            if (!System.IO.File.Exists(ini)) return true;
            foreach (var raw in System.IO.File.ReadAllLines(ini))
            {
                var l = raw.Trim(); int eq = l.IndexOf('='); if (eq < 0 || l.StartsWith("#") || l.StartsWith(";")) continue;
                if (l[..eq].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return !(l[(eq + 1)..].Trim().ToLowerInvariant() is "off" or "false" or "0" or "no");
            }
        }
        catch { }
        return true;
    }

    // true when the foreground window covers its whole monitor (games, video, F11 browsers)
    [DllImport("user32")] static extern IntPtr GetForegroundWindow();
    static bool ForegroundIsFullscreen()
    {
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero || !GetWindowRect(h, out RECT r)) return false;
        var sb = new System.Text.StringBuilder(64); GetClassName(h, sb, 64);
        if (sb.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        var mi = new MONINFO { Size = Marshal.SizeOf<MONINFO>() };
        if (!GetMonitorInfo(MonitorFromWindow(h, 2), ref mi)) return false;
        return r.L <= mi.Mon.L && r.T <= mi.Mon.T && r.R >= mi.Mon.R && r.B >= mi.Mon.B;
    }

    // ---- pause for the rest of today ----
    static string PauseFile => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiquidGlassTaskbar", "paused-until.txt");
    static DateTime? PausedUntil()
    {
        try { if (System.IO.File.Exists(PauseFile) && DateTime.TryParse(System.IO.File.ReadAllText(PauseFile).Trim(), null, System.Globalization.DateTimeStyles.RoundtripKind, out var d)) return d; } catch { }
        return null;
    }
    static void RunHidden(string exe, string args)
    {
        try { using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false }); p?.WaitForExit(15000); } catch { }
    }
    static void StopTranslucentTB()
    {
        RunHidden("taskkill.exe", "/IM TranslucentTB.exe");                // polite close: it restores the taskbar itself
        Thread.Sleep(1500);
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("TranslucentTB")) try { p.Kill(); } catch { }
    }
    static void PauseUntil(DateTime until)
    {
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PauseFile));
        System.IO.File.WriteAllText(PauseFile, until.ToString("o"));
        int me = Environment.ProcessId;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("LiquidGlassTaskbar")) if (p.Id != me) try { p.Kill(); p.WaitForExit(3000); } catch { }
        StopTranslucentTB();
        ApplyAll(0); Sweep();
        // turn back on by itself: a one-time task at midnight (runs at next login/wake if the PC is off then)
        string exe = Environment.ProcessPath;
        string ps = "Register-ScheduledTask -TaskName 'LiquidGlassTaskbar Resume' -Force " +
                    $"-Trigger (New-ScheduledTaskTrigger -Once -At '{until:yyyy-MM-ddTHH:mm:ss}') " +
                    $"-Action (New-ScheduledTaskAction -Execute '{exe}' -Argument '--resume') " +
                    "-Settings (New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries) | Out-Null";
        RunHidden("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps + "\"");
    }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--restore") { ApplyAll(0); Sweep(); return; }
        if (args.Length > 0 && args[0] == "--pause-today") { PauseUntil(DateTime.Today.AddDays(1)); return; }
        if (args.Length > 0 && args[0] == "--resume")
        {   // fired by the one-time scheduled task (or by hand): clear the pause, bring TranslucentTB back, then run normally
            try { System.IO.File.Delete(PauseFile); } catch { }
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", @"shell:AppsFolder\28017CharlesMilette.TranslucentTB_v826wp6bftszj!TranslucentTB")); } catch { }
            RunHidden("schtasks.exe", "/Delete /TN \"LiquidGlassTaskbar Resume\" /F");
        }
        else if (PausedUntil() is DateTime until && DateTime.Now < until)
        {   // paused (e.g. started at login on the paused day): keep everything off
            StopTranslucentTB(); ApplyAll(0); Sweep(); return;
        }
        Dump = args.Length > 0 && args[0] == "--dump";
        CapsVisible = args.Length > 1 && args[1] == "--caps-visible";
        using var mutex =new Mutex(true, "LiquidGlassTaskbar.Single", out bool first);
        if (!first) return;
        var f = new Overlay();
        f.StartPosition = FormStartPosition.Manual; f.Location = new Point(0, 0); f.Size = new Size(10, 10);
        f.Show();
        if (!(args.Length > 0 && args[0] == "--visible")) SetWindowDisplayAffinity(f.Handle, 0x11);   // WDA_EXCLUDEFROMCAPTURE -> we never capture ourselves
        ApplyAll(2);                                // ACCENT_ENABLE_TRANSPARENTGRADIENT, alpha 0
        Sweep();
        if (args.Length > 1 && args[0] == "--spot-test")
        {
            var st = new Spot(); Thread.Sleep(2500); st.TestRender(args[1], args.Length > 2 ? args[2] : System.IO.Path.Combine(System.IO.Path.GetTempPath(), "spot.png")); return;
        }
        if (args.Length > 2 && args[0] == "--ask-test")
        {
            try { var st = new Spot(); Thread.Sleep(2500); st.TestAsk(args[1], args[2], args.Length > 3 && args[3] != "-" ? args[3] : null, args.Length > 4 ? args[4] : null); } catch (Exception ex) { System.IO.File.WriteAllText(args[2] + ".err", ex.ToString()); } return;
        }
        if (args.Length > 1 && args[0] == "--field-test") { var ft = new Spot(); Thread.Sleep(1500); ft.TestField(args[1]); return; }
        var spot = new Spot();
        int tick = 0;
        if (!Glass && !Dock) f.Hide();              // plain transparency: no overlay at all
        var scanner = new Thread(() => { while (Dock) { IntPtr t = FindWindow("Shell_TrayWnd", null); if (t != IntPtr.Zero) ScanIcons(t); Thread.Sleep(700); } }) { IsBackground = true };
        scanner.SetApartmentState(ApartmentState.MTA); scanner.Start();
        var timer = new System.Windows.Forms.Timer { Interval = 16 };
        timer.Tick += (s, e) =>
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray == IntPtr.Zero) return;
            if (++tick % 60 == 0) ApplyAll(2);      // reapply (explorer restarts / theme changes)
            if (tick % 6 == 0) { try { Corners(f.Handle, !Corners_ || ForegroundIsFullscreen()); } catch { } }
            if (Glass || Dock) { try { Frame(f, tray); } catch { } }
        };
        timer.Start();
        Application.ApplicationExit += (s, e) => { ApplyAll(0); Corners(f.Handle, true); };
        Application.Run();
    }
}
