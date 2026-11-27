using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// "Ask": a Siri-style conversation with Claude Sonnet 5.5 (via the local `ant` CLI). The first question carries a
// screenshot of the screen; follow-ups continue the same conversation. While Claude works, a multicolour glow runs
// around the glass edge. Answers stream into a thread inside the morphing glass panel, with web-source chips.
sealed partial class Spot
{
    const string ASK_MODEL = "claude-sonnet-5-5";
    const string ASK_SYSTEM =
        "You are the quick-answer assistant inside the user's Windows search bar (like Spotlight/Siri). " +
        "The image attached to the first message is a screenshot of their screen at the moment they asked; use it whenever a question " +
        "refers to something they are looking at (\"this\", \"here\", an error, a page, code, a chart). Follow-up questions continue the same conversation. " +
        "Answer directly and briefly: lead with the answer, then at most a few short sentences or a short bullet list. " +
        "Plain text with simple '-' bullets; no headings, no tables. " +
        "Use web search only when the answer depends on current or specific facts you are not sure of; don't search for things on the screen.";

    static readonly string[] QuestionWords = { "what", "whats", "what's", "why", "how", "who", "whom", "whose", "when", "where", "which", "is", "are", "am",
        "can", "could", "should", "would", "will", "does", "do", "did", "was", "were", "has", "have", "explain", "summarize", "summarise", "translate",
        "define", "tell", "help", "ask", "compare", "describe" };

    static bool IsQuestion(string s)
    {
        s = s.Trim();
        if (s.Length < 3) return false;
        if (s.EndsWith("?")) return true;
        int sp = s.IndexOf(' '); if (sp < 0) return false;
        return QuestionWords.Contains(s[..sp].ToLowerInvariant());
    }
    static string CleanQuestion(string s) { s = s.Trim(); return s.StartsWith("ask ", StringComparison.OrdinalIgnoreCase) ? s[4..].Trim() : s; }

    // ---- conversation state ----
    sealed class Turn { public string Q = "", A = "", Error = ""; public bool Searched; public List<(string Title, string Url, bool Cited)> Sources = new(); }
    readonly List<Turn> past = new();                 // finished turns of this conversation
    string firstImage;                                 // screenshot sent with the first question
    // the live (current) turn
    bool askMode, askDone, askSearched;
    string askQ = "", askText = "", askStatus = "", askError = "";
    readonly List<(string Title, string Url, bool Cited)> askSources = new();
    readonly List<(RectangleF R, string Url)> chipRects = new();
    Process askProc; int askVer, askRun; float askScroll; bool askAutoScroll = true; float askContentH; long askStart;
    readonly object askLock = new();

    // Siri flow (iOS 27): question -> "Ask Claude" pill in the field -> bar shrinks into a dark glass orb pill with a
    // colour swirl while thinking -> springs open into a darker overlay with the answer and a follow-up composer
    bool askHint;                                      // the current search text reads as a question
    float askDark;                                     // 0..1: how far the glass has gone to the dark Siri overlay
    bool PillMode => askMode && past.Count == 0 && askText.Length == 0 && askError.Length == 0;
    float glowAmt, glowPhase;
    void UpdateGlow(float dt)
    {
        float target = askMode && !askDone ? 1f : 0f;
        glowAmt += (target - glowAmt) * (1 - MathF.Exp(-dt * (target > glowAmt ? 7f : 2.2f)));
        if (glowAmt < 0.004f) glowAmt = 0;
        glowPhase = (glowPhase + dt * 0.22f) % 1f;
        if (glowAmt > 0) dirty = true;
        float td = askMode ? 1f : 0f; float nd = askDark + (td - askDark) * (1 - MathF.Exp(-dt * 6f));
        if (Math.Abs(nd - askDark) > 0.001f) { askDark = Math.Abs(td - nd) < 0.003f ? td : nd; dirty = true; }
    }

    string AskKey() => askMode ? $"A{askVer}|{askScroll:F0}|{(askDone || askText.Length > 0 ? 0 : (int)((Stopwatch.GetTimestamp() - askStart) * 30 / Stopwatch.Frequency))}" : "";

    void CancelAsk()
    {
        if (FpsLog != null && askMode) File.AppendAllText(FpsLog, "CANCEL " + DateTime.Now.ToString("HH:mm:ss.fff") + Environment.NewLine);
        Interlocked.Increment(ref askRun);
        try { if (askProc != null && !askProc.HasExited) askProc.Kill(true); } catch { }
        askProc = null;
        if (askMode) { askMode = false; past.Clear(); firstImage = null; askVer++; itemsVer++; Render(); }
    }

    void ResetTurn(string question)
    {
        askDone = false; askSearched = false; askQ = CleanQuestion(question); askText = ""; askError = ""; askStatus = "Thinking";
        lock (askLock) askSources.Clear();
        askAutoScroll = true; askStart = Stopwatch.GetTimestamp(); askVer++;
        q = ""; cpos = 0; anchor = -1; fieldVer++;            // the field becomes the follow-up composer
    }

    // new conversation (from the "Ask Claude" row)
    void StartAsk(string question)
    {
        CancelAsk();
        askMode = true; past.Clear(); items = new(); itemsVer++; askScroll = 0;
        ResetTurn(question);
        MeasureAsk(); Render();
        firstImage = ScreenshotJpegBase64();             // the bar is excluded from capture: this is exactly what the user sees
        Launch_(askRun);
    }

    // follow-up in the same conversation
    void FollowUp(string question)
    {
        if (!askMode || !askDone || string.IsNullOrWhiteSpace(question)) return;
        Turn t = new() { Q = askQ, A = askText, Error = askError, Searched = askSearched };
        lock (askLock) t.Sources.AddRange(askSources);
        past.Add(t);
        Interlocked.Increment(ref askRun);
        ResetTurn(question);
        MeasureAsk(); Render();
        Launch_(askRun);
    }

    void Launch_(int run)
    {
        var history = past.Select(p => (p.Q, p.A.Length > 0 ? p.A : "(no answer)")).ToList();
        string question = askQ, img = firstImage;
        Task.Run(() => RunAsk(run, history, question, img));
    }

    string ScreenshotJpegBase64()
    {
        var b = Screen.PrimaryScreen.Bounds;
        IntPtr sdc = GetDC(IntPtr.Zero), mdc = CreateCompatibleDC(sdc);
        var bi = new BMI { Size = 40, W = b.Width, H = -b.Height, Planes = 1, Bpp = 32 };
        IntPtr dib = CreateDIBSection(sdc, ref bi, 0, out IntPtr bits, IntPtr.Zero, 0); IntPtr old = SelectObject(mdc, dib);
        BitBlt(mdc, 0, 0, b.Width, b.Height, sdc, b.Left, b.Top, 0x00CC0020);
        using var full = new Bitmap(b.Width, b.Height, b.Width * 4, PixelFormat.Format32bppRgb, bits);
        float k = Math.Min(1f, 1600f / Math.Max(b.Width, b.Height));       // long edge <= 1600px: readable, small, fast
        using var img = new Bitmap(Math.Max(1, (int)(b.Width * k)), Math.Max(1, (int)(b.Height * k)), PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(img)) { g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.DrawImage(full, 0, 0, img.Width, img.Height); }
        SelectObject(mdc, old); DeleteObject(dib); DeleteDC(mdc); ReleaseDC(IntPtr.Zero, sdc);
        using var ms = new MemoryStream();
        var enc = ImageCodecInfo.GetImageEncoders().First(e => e.FormatID == ImageFormat.Jpeg.Guid);
        using var ep = new EncoderParameters(1); ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
        img.Save(ms, enc, ep);
        return Convert.ToBase64String(ms.ToArray());
    }

    static string FindAnt()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            try { var p = Path.Combine(dir.Trim(), "ant.exe"); if (File.Exists(p)) return p; } catch { }
        }
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Packages");
            var hit = Directory.GetFiles(root, "ant.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (hit != null) return hit;
        }
        catch { }
        return "ant";
    }
    static string antPath;

    void RunAsk(int run, List<(string Q, string A)> history, string question, string imgB64)
    {
        try
        {
            var body = new MemoryStream();
            using (var w = new Utf8JsonWriter(body))
            {
                void UserMsg(string text, bool withImage)
                {
                    w.WriteStartObject(); w.WriteString("role", "user"); w.WriteStartArray("content");
                    if (withImage && imgB64 != null)
                    {
                        w.WriteStartObject(); w.WriteString("type", "image");
                        w.WriteStartObject("source"); w.WriteString("type", "base64"); w.WriteString("media_type", "image/jpeg"); w.WriteString("data", imgB64); w.WriteEndObject();
                        w.WriteEndObject();
                    }
                    w.WriteStartObject(); w.WriteString("type", "text"); w.WriteString("text", text); w.WriteEndObject();
                    w.WriteEndArray(); w.WriteEndObject();
                }
                w.WriteStartObject();
                w.WriteString("model", ASK_MODEL);
                w.WriteNumber("max_tokens", 8000);
                w.WriteString("fallbacks", "default");                       // a policy decline is re-served by the default fallback model
                w.WriteStartObject("output_config"); w.WriteString("effort", "low"); w.WriteEndObject();   // quick answers
                w.WriteString("system", ASK_SYSTEM);
                w.WriteStartArray("tools");
                w.WriteStartObject(); w.WriteString("type", "web_search_20260209"); w.WriteString("name", "web_search"); w.WriteNumber("max_uses", 3); w.WriteEndObject();
                w.WriteEndArray();
                w.WriteStartArray("messages");
                for (int i = 0; i < history.Count; i++)
                {
                    UserMsg(history[i].Q, i == 0);
                    w.WriteStartObject(); w.WriteString("role", "assistant"); w.WriteString("content", history[i].A); w.WriteEndObject();
                }
                UserMsg(question, history.Count == 0);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            antPath ??= FindAnt();
            var psi = new ProcessStartInfo(antPath, "beta:messages create --beta server-side-fallback-2026-07-01 --stream --format jsonl")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false), StandardInputEncoding = new UTF8Encoding(false),
            };
            var p = Process.Start(psi);
            if (run != askRun) { try { p.Kill(true); } catch { } return; }
            askProc = p;
            var errSb = new StringBuilder();
            p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (errSb) errSb.AppendLine(e.Data); };
            p.BeginErrorReadLine();
            p.StandardInput.BaseStream.Write(body.ToArray()); p.StandardInput.Close();

            int searchBlock = -1; var searchJson = new StringBuilder();
            string line;
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (run != askRun) return;
                if (line.Length == 0 || line[0] != '{') continue;
                JsonElement ev; try { ev = JsonDocument.Parse(line).RootElement; } catch { continue; }
                string type = ev.TryGetProperty("type", out var t) ? t.GetString() : "";
                if (type == "content_block_start")
                {
                    var cb = ev.GetProperty("content_block"); string ct = cb.GetProperty("type").GetString();
                    if (ct == "server_tool_use" && cb.TryGetProperty("name", out var nm) && nm.GetString() == "web_search")
                    {
                        searchBlock = ev.GetProperty("index").GetInt32(); searchJson.Clear();
                        string sq = cb.TryGetProperty("input", out var inp) && inp.TryGetProperty("query", out var qq) ? qq.GetString() : null;
                        Post(run, () => { askSearched = true; askStatus = sq != null ? $"Searching the web for “{sq}”" : "Searching the web"; MeasureAsk(); askVer++; Render(); });
                    }
                    else if (ct == "web_search_tool_result" && cb.TryGetProperty("content", out var res) && res.ValueKind == JsonValueKind.Array)
                    {
                        lock (askLock)
                            foreach (var r in res.EnumerateArray())
                                if (r.TryGetProperty("url", out var u)) AddSource(r.TryGetProperty("title", out var ti) ? ti.GetString() : u.GetString(), u.GetString(), false);
                        Post(run, () => { askStatus = "Reading results"; MeasureAsk(); askVer++; Render(); });
                    }
                    else if (ct == "text" && cb.TryGetProperty("citations", out var cits) && cits.ValueKind == JsonValueKind.Array)
                        lock (askLock) foreach (var c in cits.EnumerateArray()) AddCitation(c);
                }
                else if (type == "content_block_delta")
                {
                    var d = ev.GetProperty("delta"); string dt = d.GetProperty("type").GetString();
                    if (dt == "text_delta")
                    {
                        string txt = d.GetProperty("text").GetString();
                        Post(run, () => { askText += txt; askStatus = ""; MeasureAsk(); askVer++; Render(); });
                    }
                    else if (dt == "citations_delta" && d.TryGetProperty("citation", out var c)) lock (askLock) AddCitation(c);
                    else if (dt == "input_json_delta" && ev.GetProperty("index").GetInt32() == searchBlock && d.TryGetProperty("partial_json", out var pj))
                    {
                        searchJson.Append(pj.GetString());
                        try
                        {
                            using var sj = JsonDocument.Parse(searchJson.ToString());
                            if (sj.RootElement.TryGetProperty("query", out var q2)) { string qs = q2.GetString(); Post(run, () => { askStatus = $"Searching the web for “{qs}”"; MeasureAsk(); askVer++; }); }
                        }
                        catch { }
                    }
                }
                else if (type == "message_delta" && ev.TryGetProperty("delta", out var md) && md.TryGetProperty("stop_reason", out var sr) && sr.GetString() == "refusal")
                    Post(run, () => { askError = "Claude declined to answer this one."; askVer++; });
                else if (type == "error")
                {
                    string msg = ev.TryGetProperty("error", out var er) && er.TryGetProperty("message", out var m) ? m.GetString() : line;
                    Post(run, () => { askError = msg; askVer++; });
                }
            }
            p.WaitForExit(5000);
            string err; lock (errSb) err = errSb.ToString().Trim();
            Post(run, () =>
            {
                askDone = true; askStatus = "";
                if (askText.Length == 0 && askError.Length == 0) askError = err.Length > 0 ? FirstLine(err) : "No answer came back.";
                MeasureAsk(); askVer++; Render();
            });
        }
        catch (Exception ex)
        {
            Post(run, () => { askDone = true; askStatus = ""; askError = "Couldn't reach Claude: " + ex.Message; MeasureAsk(); askVer++; Render(); });
        }
    }

    static string FirstLine(string s) { var l = s.Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0) ?? s; return l.Length > 220 ? l[..220] + "…" : l; }

    void AddSource(string title, string url, bool cited)
    {
        if (string.IsNullOrEmpty(url)) return;
        int i = askSources.FindIndex(x => x.Url == url);
        if (i >= 0) { if (cited && !askSources[i].Cited) askSources[i] = (askSources[i].Title, url, true); return; }
        askSources.Add((string.IsNullOrWhiteSpace(title) ? url : title, url, cited));
    }
    void AddCitation(JsonElement c)
    {
        if (c.TryGetProperty("url", out var u)) AddSource(c.TryGetProperty("title", out var t) ? t.GetString() : u.GetString(), u.GetString(), true);
    }

    void Post(int run, Action a) { try { BeginInvoke(new Action(() => { if (run == askRun && askMode) a(); })); } catch { } }

    // ---- thread layout (unscaled px) ----
    const int ASK_TOP = 14, ASK_PAD = 16, CHIP_H = 30, TURN_GAP = 18;
    float AskTextW => W / S - 56;
    float AskMaxBody => (maxH / S) - INPUT_H - ASK_TOP - ASK_PAD;

    enum El { Q, A, Status, Chips }
    readonly List<(El Kind, string Text, float Y, float H, List<(string Title, string Url, bool Cited)> Src, bool Err)> askLayout = new();

    static string Display(string md)
    {
        var sb = new StringBuilder();
        foreach (var raw in md.Replace("\r", "").Split('\n'))
        {
            string l = raw.TrimEnd();
            string t = l.TrimStart();
            if (t.StartsWith("#")) l = t.TrimStart('#').Trim();
            else if (t.StartsWith("- ") || t.StartsWith("* ")) l = new string(' ', Math.Min(4, l.Length - t.Length)) + "•  " + t[2..];
            sb.AppendLine(l.Replace("**", "").Replace("__", "").Replace("`", ""));
        }
        return sb.ToString().TrimEnd();
    }

    readonly Bitmap measureBmp = new(1, 1);
    void MeasureAsk()
    {
        askLayout.Clear();
        using var g = Graphics.FromImage(measureBmp);
        using var fA = new Font("Segoe UI", 15 * S, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fQ = new Font("Segoe UI Semibold", 14 * S, FontStyle.Regular, GraphicsUnit.Pixel);
        int wpx = (int)(AskTextW * S);
        float H(string s, Font f) => s.Length == 0 ? 0 : g.MeasureString(s, f, wpx).Height / S;
        float y = 0;
        void AddTurn(string qText, string a, string err, List<(string, string, bool)> src, bool live)
        {
            if (y > 0) y += TURN_GAP;
            float hq = H(qText, fQ); askLayout.Add((El.Q, qText, y, hq, null, false)); y += hq + 6;
            string body = err.Length > 0 && a.Length == 0 ? err : Display(a);
            if (live && body.Length == 0) { askLayout.Add((El.Status, askStatus, y, 24, null, false)); y += 24; }
            else if (body.Length > 0)
            {
                float ha = H(body, fA); askLayout.Add((El.A, body, y, ha, null, err.Length > 0 && a.Length == 0)); y += ha;
                if (live && !askDone && askStatus.Length > 0) { y += 4; askLayout.Add((El.Status, askStatus, y, 24, null, false)); y += 24; }
            }
            if (src != null && src.Count > 0 && (!live || askDone)) { y += 10; askLayout.Add((El.Chips, "", y, CHIP_H, src, false)); y += CHIP_H; }
        }
        foreach (var t in past) AddTurn(t.Q, t.A, t.Error, t.Sources, false);
        List<(string, string, bool)> cur; lock (askLock) cur = askSources.ToList();
        AddTurn(askQ, askText, askError, cur, true);
        askContentH = y;
        if (askAutoScroll) askScroll = Math.Max(0, y - AskMaxBody);
    }

    const int PILL_H = 60;
    string PillCaption() => askStatus.StartsWith("Searching") ? "Searching the web" : askStatus == "Reading results" ? "Reading results" : "Thinking";
    float PillWidth()
    {
        using var g = Graphics.FromImage(measureBmp);
        using var f = new Font("Segoe UI Semibold", 15 * S, FontStyle.Regular, GraphicsUnit.Pixel);
        return Math.Min(W, (10 + 40 + 14) * S + g.MeasureString(PillCaption(), f).Width + 48 * S);
    }
    float AskTargetW() => PillMode ? PillWidth() : W;
    float ComposerTop() => (ASK_TOP + Math.Min(askContentH, AskMaxBody) + ASK_PAD) * S;      // scaled px
    float AskHeight() => PillMode ? PILL_H * S : Math.Min(maxH, ComposerTop() + INPUT_H * S);

    void DrawAsk(Graphics g, float s)
    {
        if (PillMode) { DrawPill(g, s); return; }
        using (var sep = new Pen(Color.FromArgb(46, 255, 255, 255), 1)) { float ys = ComposerTop() - 1; g.DrawLine(sep, 20 * s, ys, W - 20 * s, ys); }
        float top = ASK_TOP, viewH = Math.Min(askContentH, AskMaxBody);
        var view = new RectangleF(0, top * s, W, viewH * s + 2 * s);
        var oldClip = g.Clip; g.SetClip(view, CombineMode.Intersect);
        using var fA = new Font("Segoe UI", 15 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fQ = new Font("Segoe UI Semibold", 14 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        using var fS = new Font("Segoe UI Semibold", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        using var qb = new SolidBrush(Color.FromArgb(150, 255, 255, 255));
        using var ab = new SolidBrush(Color.FromArgb(245, 255, 255, 255));
        using var eb = new SolidBrush(Color.FromArgb(255, 255, 160, 150));
        chipRects.Clear();
        float x0 = 28 * s, tw = AskTextW * s;
        foreach (var e in askLayout)
        {
            float y = (top + e.Y - askScroll) * s;
            if (y > view.Bottom || y + e.H * s < view.Top) continue;
            switch (e.Kind)
            {
                case El.Q:
                    T(g, e.Text, fQ, qb, new RectangleF(x0, y, tw, e.H * s + 4 * s), new StringFormat());
                    break;
                case El.A:
                    T(g, e.Text, fA, e.Err ? eb : ab, new RectangleF(x0, y, tw, e.H * s + 40 * s), new StringFormat());
                    break;
                case El.Status:
                    DrawOrb(g, x0 + 9 * s, y + 10 * s, 9 * s, true);
                    DrawStatus(g, e.Text, fS, x0 + 26 * s, y);
                    break;
                case El.Chips:
                    DrawChips(g, e.Src, x0, y, s);
                    break;
            }
        }
        g.Clip = oldClip;
        if (askContentH > AskMaxBody + 1 && askScroll < askContentH - AskMaxBody - 1)
        {   // soft fade at the bottom edge when there's more below
            using var fade = new LinearGradientBrush(new RectangleF(0, view.Bottom - 22 * s, 1, 22 * s), Color.FromArgb(0, 20, 22, 28), Color.FromArgb(150, 20, 22, 28), 90f);
            g.FillRectangle(fade, x0, view.Bottom - 22 * s, tw, 22 * s);
        }
    }

    // the compact orb pill shown while Claude thinks about the first question
    void DrawPill(Graphics g, float s)
    {
        float pw = AskTargetW(), x0 = (W - pw) / 2f, h = PILL_H * s, r = 20 * s;
        DrawOrb(g, x0 + 10 * s + r, h / 2, r, true);
        using var f = new Font("Segoe UI Semibold", 15 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        var sz = g.MeasureString(PillCaption(), f);
        DrawStatus(g, PillCaption(), f, x0 + 10 * s + 2 * r + 14 * s, (h - sz.Height) / 2);
    }

    // Siri's orb: dark liquid glass with a slowly swirling multicolour core (the only colour in the UI) + loading ring
    void DrawOrb(Graphics g, float cx, float cy, float r, bool busy)
    {
        float t = (Stopwatch.GetTimestamp() - askStart) / (float)Stopwatch.Frequency;
        var st = g.Save();
        using (var clip = new GraphicsPath()) { clip.AddEllipse(cx - r, cy - r, r * 2, r * 2); g.SetClip(clip, CombineMode.Intersect); }
        using (var bb = new SolidBrush(Color.FromArgb(255, 14, 14, 20))) g.FillEllipse(bb, cx - r, cy - r, r * 2, r * 2);
        for (int i = 0; i < GlowPal.Length; i++)
        {
            float a = t * (0.9f + 0.23f * i) + i * 1.26f, br = r * (0.62f + 0.12f * MathF.Sin(t * 1.7f + i));
            float bx = cx + MathF.Cos(a) * r * 0.42f, by = cy + MathF.Sin(a * 1.13f) * r * 0.42f;
            using var p = new GraphicsPath(); p.AddEllipse(bx - br, by - br, br * 2, br * 2);
            using var pg = new PathGradientBrush(p) { CenterColor = Color.FromArgb(busy ? 210 : 150, (int)GlowPal[i].R, (int)GlowPal[i].G, (int)GlowPal[i].B), SurroundColors = new[] { Color.FromArgb(0, (int)GlowPal[i].R, (int)GlowPal[i].G, (int)GlowPal[i].B) } };
            g.FillPath(pg, p);
        }
        using (var hl = new LinearGradientBrush(new RectangleF(cx - r, cy - r, r * 2, r * 1.2f), Color.FromArgb(90, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
            g.FillEllipse(hl, cx - r * 0.8f, cy - r * 0.95f, r * 1.6f, r * 1.1f);      // glass highlight
        g.Restore(st);
        using (var rim = new Pen(Color.FromArgb(80, 255, 255, 255), 1)) g.DrawEllipse(rim, cx - r, cy - r, r * 2, r * 2);
        if (busy)
        {   // loading indicator: a short bright arc running around the orb
            using var arc = new Pen(Color.FromArgb(220, 255, 255, 255), Math.Max(1.5f, r * 0.09f)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            float rr = r + r * 0.18f; g.DrawArc(arc, cx - rr, cy - rr, rr * 2, rr * 2, (t * 300f) % 360f, 70f);
        }
    }

    // "Ask Claude" pill shown inside the search field when the text reads as a question; returns the width it uses
    float DrawAskPill(Graphics g, float s)
    {
        using var f = new Font("Segoe UI Semibold", 13 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        string label = "Ask Claude"; var tsz = g.MeasureString(label, f);
        float h = 32 * s, w = tsz.Width + 58 * s, x = W - 20 * s - w, y = (INPUT_H * s - h) / 2;
        using (var p = RR(new RectangleF(x, y, w, h), h / 2))
        {
            using var fb = new SolidBrush(Color.FromArgb(60, 255, 255, 255)); g.FillPath(fb, p);
            using var pen = new Pen(Color.FromArgb(90, 255, 255, 255), 1); g.DrawPath(pen, p);
        }
        DrawOrb(g, x + 6 * s + 10 * s, y + h / 2, 10 * s, false);
        using (var wb = new SolidBrush(Color.FromArgb(240, 255, 255, 255))) g.DrawString(label, f, wb, x + 32 * s, y + (h - tsz.Height) / 2);
        using (var kb = new SolidBrush(Color.FromArgb(140, 255, 255, 255))) g.DrawString("↵", f, kb, x + w - 20 * s, y + (h - tsz.Height) / 2);
        return w + 12 * s;
    }

    // shimmering status text + three breathing dots: the "thinking" animation
    void DrawStatus(Graphics g, string status, Font f, float x, float y)
    {
        float s = S;
        if (string.IsNullOrEmpty(status)) status = "Thinking";
        float tsec = (Stopwatch.GetTimestamp() - askStart) / (float)Stopwatch.Frequency;
        var sz = g.MeasureString(status, f);
        using (var tr = new SolidBrush(Color.FromArgb(120, 255, 255, 255))) g.DrawString(status, f, tr, x, y);
        float sweep = ((tsec * 0.9f) % 1.6f - 0.3f) * sz.Width;
        var band = new RectangleF(x + sweep - 60 * s, y, 120 * s, sz.Height);
        using (var lg = new LinearGradientBrush(band, Color.White, Color.White, 0f))
        {
            lg.InterpolationColors = new ColorBlend(3) { Colors = new[] { Color.FromArgb(0, 255, 255, 255), Color.FromArgb(255, 255, 255, 255), Color.FromArgb(0, 255, 255, 255) }, Positions = new[] { 0f, 0.5f, 1f } };
            var clip = g.Clip; g.SetClip(band, CombineMode.Intersect); g.DrawString(status, f, lg, x, y); g.Clip = clip;
        }
        float dx = x + sz.Width + 2 * s;
        for (int i = 0; i < 3; i++)
        {
            float ph = MathF.Sin((tsec * 6f) - i * 0.9f) * 0.5f + 0.5f;
            using var db = new SolidBrush(Color.FromArgb((int)(90 + 160 * ph), 255, 255, 255));
            float r = (2.2f + 1.0f * ph) * s; g.FillEllipse(db, dx + i * 9 * s, y + sz.Height / 2 - r, r * 2, r * 2);
        }
    }

    void DrawChips(Graphics g, List<(string Title, string Url, bool Cited)> src, float x0, float y, float s)
    {
        var show = src.Where(x => x.Cited).Concat(src.Where(x => !x.Cited)).GroupBy(x => Host(x.Url)).Select(x => x.First()).Take(4).ToList();
        float cx = x0;
        using var cf = new Font("Segoe UI", 12 * s, FontStyle.Regular, GraphicsUnit.Pixel);
        foreach (var it in show)
        {
            string label = Host(it.Url); var tsz = g.MeasureString(label, cf);
            float cw = tsz.Width + 34 * s; if (cx + cw > W - 24 * s) break;
            var r = new RectangleF(cx, y, cw, CHIP_H * s - 4 * s);
            using (var p = RR(r, r.Height / 2)) { using var fb = new SolidBrush(Color.FromArgb(40, 255, 255, 255)); g.FillPath(fb, p); using var pen = new Pen(Color.FromArgb(70, 255, 255, 255), 1); g.DrawPath(pen, p); }
            using (var ib = new SolidBrush(Color.FromArgb(255, 10, 132, 255))) g.FillEllipse(ib, r.X + 10 * s, r.Y + r.Height / 2 - 4 * s, 8 * s, 8 * s);
            using (var wb2 = new SolidBrush(Color.FromArgb(225, 255, 255, 255))) g.DrawString(label, cf, wb2, r.X + 22 * s, r.Y + (r.Height - tsz.Height) / 2);
            chipRects.Add((r, it.Url)); cx += cw + 8 * s;
        }
    }

    static string Host(string url) { try { var h = new Uri(url).Host; return h.StartsWith("www.") ? h[4..] : h; } catch { return url; } }

    bool AskClick(int x, int y)
    {
        x -= G; y -= G;
        foreach (var c in chipRects) if (c.R.Contains(x, y)) { OpenUrl(c.Url); Close_(); return true; }
        return false;
    }

    // every web link the bar opens goes to Opera Neon (falls back to the default browser if it's ever uninstalled)
    static void OpenUrl(string url)
    {
        try
        {
            string neon = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Opera Neon", "opera.exe");
            if (File.Exists(neon)) { Process.Start(new ProcessStartInfo(neon) { ArgumentList = { url }, UseShellExecute = false }); return; }
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    protected override void OnMouseWheel(MouseEventArgs e) { base.OnMouseWheel(e); if (askMode) ScrollAsk(-e.Delta / 120f * 40f); }
    void ScrollAsk(float by)
    {
        float max = Math.Max(0, askContentH - AskMaxBody);
        askScroll = Math.Clamp(askScroll + by, 0, max); askAutoScroll = askScroll >= max - 1; askVer++; dirty = true;
    }

    // the colour of the glow at a point on the edge (t in 0..1 around the shape): Apple-Intelligence-like palette
    static readonly (float R, float G, float B)[] GlowPal = { (255, 103, 120), (255, 186, 113), (245, 185, 234), (141, 153, 255), (188, 130, 243) };
    static void GlowColor(float t, out float r, out float g, out float b)
    {
        t = (t % 1f + 1f) % 1f * GlowPal.Length; int i = (int)t; float f = t - i; var a = GlowPal[i % GlowPal.Length]; var c = GlowPal[(i + 1) % GlowPal.Length];
        f = f * f * (3 - 2 * f);
        r = a.R + (c.R - a.R) * f; g = a.G + (c.G - a.G) * f; b = a.B + (c.B - a.B) * f;
    }
}

sealed partial class Spot
{
    // test hook: ask a real question (+ optional follow-up), wait for the streamed answers, render the panel to a PNG
    public void TestAsk(string question, string path, string midPath = null, string followUp = null)
    {
        Open(); q = question; Refresh_(); StartAsk(question);
        var sw = Stopwatch.StartNew(); bool savedMid = midPath == null;
        void Wait()
        {
            while (!askDone && sw.ElapsedMilliseconds < 90000)
            {
                Application.DoEvents(); Thread.Sleep(15);
                if (!savedMid && sw.ElapsedMilliseconds > 900) { glowAmt = 1; SaveComposite(midPath); savedMid = true; }
            }
            Application.DoEvents();
        }
        Wait();
        if (followUp != null) { FollowUp(followUp); sw.Restart(); Wait(); }
        glowAmt = 0;
        SaveComposite(path);
        File.WriteAllText(path + ".txt", $"done={askDone} searched={askSearched} turns={past.Count + 1} secs={sw.Elapsed.TotalSeconds:F1}\nerror={askError}\n---\n" +
            string.Join("\n---\n", past.Select(p => "Q: " + p.Q + "\nA: " + p.A)) + "\n---\nQ: " + askQ + "\nA: " + askText);
    }
    void SaveComposite(string path)
    {
        animH = targetH = CurH(); appear = 1; velH = 0; animW = askMode ? AskTargetW() : W; velW = 0; askDark = askMode ? 1 : 0;
        using var bmp = Frame_(out int hh); int mg = (int)(M * S);
        using var bg = new Bitmap(snapW, snapH, PixelFormat.Format32bppArgb);
        var bd = bg.LockBits(new Rectangle(0, 0, snapW, snapH), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb); Marshal.Copy(snap, 0, bd.Scan0, snap.Length); bg.UnlockBits(bd);
        using (var g = Graphics.FromImage(bg)) g.DrawImage(bmp, mg - G, mg - G);
        bg.Save(path, ImageFormat.Png);
    }

    public void TestField(string dir)
    {
        Open();
        var m = new Message(); bool K(Keys k) => ProcessCmdKey(ref m, k);
        Insert("hello wide world");
        K(Keys.Left); K(Keys.Left); K(Keys.Left); Insert("X");
        string s1 = $"{q}|cpos={cpos}";
        K(Keys.Control | Keys.Left); K(Keys.Control | Keys.Left);
        K(Keys.Shift | Keys.Control | Keys.Right);
        string s2 = $"{q}|cpos={cpos}|sel={(HasSel ? q[SelRange.A..SelRange.B] : "")}";
        SaveComposite(Path.Combine(dir, "field-sel.png"));
        Insert("big ");
        K(Keys.Home); K(Keys.Delete); K(Keys.End); K(Keys.Back);
        string s3 = $"{q}|cpos={cpos}";
        K(Keys.Control | Keys.A); K(Keys.Back);
        string s4 = $"[{q}]|cpos={cpos}";
        File.WriteAllText(Path.Combine(dir, "field.txt"), string.Join("\n", s1, s2, s3, s4));
    }
}
