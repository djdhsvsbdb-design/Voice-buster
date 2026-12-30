using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class Winmm
{
    [StructLayout(LayoutKind.Sequential)]
    public struct WaveFormat
    {
        public ushort tag, channels;
        public uint rate, bytesPerSec;
        public ushort blockAlign, bits, extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WaveHdr
    {
        public IntPtr data;
        public uint length, recorded;
        public IntPtr user;
        public uint flags, loops;
        public IntPtr next, reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct InCaps
    {
        public ushort mid, pid;
        public uint version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string name;
        public uint formats;
        public ushort channels, reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct OutCaps
    {
        public ushort mid, pid;
        public uint version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string name;
        public uint formats;
        public ushort channels, reserved;
        public uint support;
    }

    [DllImport("winmm.dll")] public static extern int waveInGetNumDevs();
    [DllImport("winmm.dll")] public static extern int waveOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] public static extern int waveInGetDevCaps(IntPtr id, out InCaps caps, int size);
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)] public static extern int waveOutGetDevCaps(IntPtr id, out OutCaps caps, int size);
    [DllImport("winmm.dll")] public static extern int waveInOpen(out IntPtr h, int id, ref WaveFormat f, IntPtr callback, IntPtr inst, int flags);
    [DllImport("winmm.dll")] public static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveInStart(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveInReset(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveInClose(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveOutOpen(out IntPtr h, int id, ref WaveFormat f, IntPtr callback, IntPtr inst, int flags);
    [DllImport("winmm.dll")] public static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] public static extern int waveOutReset(IntPtr h);
    [DllImport("winmm.dll")] public static extern int waveOutClose(IntPtr h);

    public const int Samples = 480;          // 10 ms at 48 kHz
    public const int Bytes = Samples * 2;
    public static readonly int HdrSize = Marshal.SizeOf(typeof(WaveHdr));
    static readonly int FlagsOffset = (int)Marshal.OffsetOf(typeof(WaveHdr), "flags");

    public static int Flags(IntPtr hdr) { return Marshal.ReadInt32(hdr, FlagsOffset); }

    public static WaveFormat Format()
    {
        WaveFormat f = new WaveFormat();
        f.tag = 1; f.channels = 1; f.rate = 48000; f.bits = 16; f.blockAlign = 2; f.bytesPerSec = 96000;
        return f;
    }

    public static IntPtr NewHeader()
    {
        IntPtr p = Marshal.AllocHGlobal(HdrSize);
        WaveHdr h = new WaveHdr();
        h.data = Marshal.AllocHGlobal(Bytes);
        h.length = Bytes;
        Marshal.StructureToPtr(h, p, false);
        return p;
    }

    public static void FreeHeader(IntPtr p)
    {
        WaveHdr h = (WaveHdr)Marshal.PtrToStructure(p, typeof(WaveHdr));
        Marshal.FreeHGlobal(h.data);
        Marshal.FreeHGlobal(p);
    }
}

class Output
{
    IntPtr handle;
    IntPtr[] headers = new IntPtr[6];

    public Output(int device)
    {
        Winmm.WaveFormat f = Winmm.Format();
        if (Winmm.waveOutOpen(out handle, device, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0)
            throw new Exception("Не удалось открыть устройство вывода.");
        for (int i = 0; i < headers.Length; i++)
        {
            headers[i] = Winmm.NewHeader();
            Winmm.waveOutPrepareHeader(handle, headers[i], Winmm.HdrSize);
        }
    }

    // If every buffer is still queued, the block is dropped so that delay cannot grow.
    public void Write(short[] samples)
    {
        foreach (IntPtr p in headers)
        {
            if ((Winmm.Flags(p) & 0x10) != 0) continue;   // WHDR_INQUEUE
            Marshal.Copy(samples, 0, Marshal.ReadIntPtr(p), samples.Length);
            Winmm.waveOutWrite(handle, p, Winmm.HdrSize);
            return;
        }
    }

    public void Close()
    {
        Winmm.waveOutReset(handle);
        foreach (IntPtr p in headers)
        {
            Winmm.waveOutUnprepareHeader(handle, p, Winmm.HdrSize);
            Winmm.FreeHeader(p);
        }
        Winmm.waveOutClose(handle);
    }
}

class Engine
{
    public volatile float Gain = 1f, Level = 0f;
    public volatile float EqLow = 1f, EqMid = 1f, EqHigh = 1f;
    public volatile float GateThreshold = 0f;      // 0 = noise gate off
    public volatile int Effect = 0, PttKey = 0;    // 0 = push-to-talk off
    public volatile bool Muted = false, Listen = false;
    public volatile int TestState = 0;             // 0 idle, 1 recording, 2 playing

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

    IntPtr input;
    IntPtr[] headers = new IntPtr[8];
    Output main, monitor;
    Thread thread;
    volatile bool running;
    AutoResetEvent ready = new AutoResetEvent(false);

    const int Window = 1440;
    const int TestBlocks = 500;                    // 5 seconds
    short[][] test = new short[TestBlocks][];
    int testPos;
    float[] ring = new float[8192];
    float[] echo = new float[12000];
    int ringPos, echoPos, hold;
    double delay, phase;
    float low, high, prev, eqLp, eqHp, envelope, gate = 1f;

    public bool CanTest { get { return running && monitor != null; } }

    public void StartTest()
    {
        if (!CanTest || TestState != 0) return;
        testPos = 0;
        TestState = 1;
    }

    public void Start(int inDevice, int outDevice, int monitorDevice)
    {
        Winmm.WaveFormat f = Winmm.Format();
        const int CallbackEvent = 0x50000;
        if (Winmm.waveInOpen(out input, inDevice, ref f, ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent) != 0)
            throw new Exception("Не удалось открыть микрофон. Проверьте доступ к микрофону в Windows.");
        try
        {
            if (outDevice >= 0) main = new Output(outDevice);
            if (monitorDevice >= 0) monitor = new Output(monitorDevice);
        }
        catch
        {
            if (main != null) main.Close();
            main = null;
            Winmm.waveInClose(input);
            throw;
        }
        for (int i = 0; i < headers.Length; i++)
        {
            headers[i] = Winmm.NewHeader();
            Winmm.waveInPrepareHeader(input, headers[i], Winmm.HdrSize);
            Winmm.waveInAddBuffer(input, headers[i], Winmm.HdrSize);
        }
        running = true;
        thread = new Thread(Loop);
        thread.IsBackground = true;
        thread.Priority = ThreadPriority.Highest;
        thread.Start();
        Winmm.waveInStart(input);
    }

    void Loop()
    {
        short[] buffer = new short[Winmm.Samples];
        int next = 0;
        while (running)
        {
            ready.WaitOne(100);
            while (running && (Winmm.Flags(headers[next]) & 1) != 0)   // WHDR_DONE
            {
                IntPtr p = headers[next];
                Marshal.Copy(Marshal.ReadIntPtr(p), buffer, 0, buffer.Length);
                Process(buffer);
                if (main != null) main.Write(buffer);
                if (monitor != null)
                {
                    if (TestState == 1)
                    {
                        test[testPos++] = (short[])buffer.Clone();
                        if (testPos == TestBlocks) { testPos = 0; TestState = 2; }
                    }
                    else if (TestState == 2)
                    {
                        monitor.Write(test[testPos++]);
                        if (testPos == TestBlocks) TestState = 0;
                    }
                    else if (Listen) monitor.Write(buffer);
                }
                Winmm.waveInAddBuffer(input, p, Winmm.HdrSize);
                next = (next + 1) % headers.Length;
            }
        }
    }

    void Process(short[] b)
    {
        int key = PttKey;
        bool silent = Muted || (key != 0 && (GetAsyncKeyState(key) & 0x8000) == 0);
        float threshold = GateThreshold;
        float peak = 0f;
        for (int i = 0; i < b.Length; i++)
        {
            float x = b[i] / 32768f;

            // noise gate: opens quickly, holds 200 ms, closes smoothly
            envelope = Math.Max(Math.Abs(x), envelope * 0.999f);
            if (envelope >= threshold) hold = 9600;
            else if (hold > 0) hold--;
            float target = hold > 0 || threshold <= 0f ? 1f : 0f;
            gate += (target - gate) * (target > gate ? 0.01f : 0.001f);
            x *= gate;

            switch (Effect)
            {
                case 1: x = Shift(x, 0.75); break;
                case 2: // robot
                    phase += 2 * Math.PI * 60 / 48000;
                    if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
                    x *= (float)Math.Sin(phase) * 1.4f;
                    break;
                case 3: // radio
                    low += 0.33f * (x - low);
                    high = 0.96f * (high + low - prev);
                    prev = low;
                    x = (float)Math.Tanh(high * 3f) * 0.6f;
                    break;
                case 4: // echo
                    x += echo[echoPos] * 0.45f;
                    echo[echoPos] = x;
                    echoPos = (echoPos + 1) % echo.Length;
                    break;
                case 5: x = Shift(x, 1.1); break;   // young adult, 20-25
            }

            // equalizer: low below about 250 Hz, high above about 3 kHz
            eqLp += 0.032f * (x - eqLp);
            eqHp += 0.325f * (x - eqHp);
            float bass = eqLp, treble = x - eqHp;
            x = bass * EqLow + (x - bass - treble) * EqMid + treble * EqHigh;

            x *= Gain;
            float a = Math.Abs(x);
            if (a > 0.8f) x = Math.Sign(x) * (0.8f + 0.2f * (float)Math.Tanh((a - 0.8f) / 0.2f));
            if (silent) x = 0f;
            if (Math.Abs(x) > peak) peak = Math.Abs(x);
            b[i] = (short)(x * 32767f);
        }
        Level = peak;
    }

    // Changes pitch with two crossfaded delay taps.
    float Shift(float x, double ratio)
    {
        ring[ringPos] = x;
        delay += 1 - ratio;
        if (delay >= Window) delay -= Window;
        if (delay < 0) delay += Window;
        float result = 0f;
        for (int k = 0; k < 2; k++)
        {
            double d = (delay + k * Window / 2) % Window;
            double at = (ringPos - d + ring.Length) % ring.Length;
            int i = (int)at;
            float frac = (float)(at - i);
            float s = ring[i] * (1 - frac) + ring[(i + 1) % ring.Length] * frac;
            double w = Math.Sin(Math.PI * d / Window);
            result += s * (float)(w * w);
        }
        ringPos = (ringPos + 1) % ring.Length;
        return result;
    }

    public void Stop()
    {
        if (!running) return;
        running = false;
        ready.Set();
        thread.Join();
        Winmm.waveInReset(input);
        foreach (IntPtr p in headers)
        {
            Winmm.waveInUnprepareHeader(input, p, Winmm.HdrSize);
            Winmm.FreeHeader(p);
        }
        Winmm.waveInClose(input);
        if (main != null) main.Close();
        if (monitor != null) monitor.Close();
        main = null; monitor = null;
        TestState = 0;
        Level = 0f;
    }
}

class Canvas : Panel
{
    public Canvas() { DoubleBuffered = true; }
}

static class Ui
{
    public static readonly Color Back = Color.FromArgb(12, 12, 24);
    public static readonly Color Side = Color.FromArgb(24, 21, 45);
    public static readonly Color Card = Color.FromArgb(25, 23, 46);
    public static readonly Color Line = Color.FromArgb(45, 40, 73);
    public static readonly Color Accent = Color.FromArgb(132, 61, 255);
    public static readonly Color Soft = Color.FromArgb(165, 148, 220);
    public static readonly Color Green = Color.FromArgb(24, 232, 90);
    public const string Icons = "Segoe MDL2 Assets";

    public static void Smooth(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
    }

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        float d = radius * 2;
        GraphicsPath p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Box(Graphics g, RectangleF r, float radius, Color fill, Color border)
    {
        using (GraphicsPath p = Round(r, radius))
        using (SolidBrush b = new SolidBrush(fill))
        using (Pen pen = new Pen(border))
        {
            g.FillPath(b, p);
            g.DrawPath(pen, p);
        }
    }

    public static void Text(Graphics g, string text, float size, FontStyle style, Color color, float x, float y)
    {
        using (Font f = new Font("Segoe UI", size, style, GraphicsUnit.Pixel))
        using (SolidBrush b = new SolidBrush(color))
            g.DrawString(text, f, b, x, y);
    }

    public static void Centered(Graphics g, string text, string font, float size, Color color, RectangleF r)
    {
        using (Font f = new Font(font, size, FontStyle.Regular, GraphicsUnit.Pixel))
        using (SolidBrush b = new SolidBrush(color))
        using (StringFormat format = new StringFormat())
        {
            format.Alignment = StringAlignment.Center;
            format.LineAlignment = StringAlignment.Center;
            g.DrawString(text, f, b, r, format);
        }
    }
}

class MainForm : Form
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int key);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicBoost\\settings.txt");
    static readonly int[] PttKeys = { 0x56, 0x54, 0x14, 0x05, 0x06, 0xA4 };

    const int MaxDb = 30;
    static readonly Rectangle SliderArea = new Rectangle(45, 276, 553, 30);
    static readonly Rectangle ToggleCard = new Rectangle(23, 379, 795, 90);
    static readonly Rectangle MeterCard = new Rectangle(23, 488, 512, 92);
    static readonly Rectangle AdvancedCard = new Rectangle(552, 488, 266, 92);
    static readonly Rectangle MinButton = new Rectangle(886, 8, 40, 34);
    static readonly Rectangle CloseButton = new Rectangle(932, 8, 40, 34);

    Engine engine = new Engine();
    ComboBox mic = Combo(), output = Combo(), phones = Combo(), effect = Combo(), pttKey = Combo();
    TrackBar gateLevel = Slider(1, 100, 20, 10);
    TrackBar eqLow = Slider(-12, 12, 0, 3), eqMid = Slider(-12, 12, 0, 3), eqHigh = Slider(-12, 12, 0, 3);
    Label gateText = new Label(), eqText = new Label(), status = new Label();
    CheckBox listen = Check(), mute = Check(), gate = Check(), ptt = Check(), tray = Check();
    Button testButton = new Button();
    NotifyIcon icon = new NotifyIcon();
    readonly Image micImage = LoadImage();
    Canvas side = new Canvas(), home = new Canvas(), settings = new Canvas(), about = new Canvas();
    bool running, failed, dragging;
    int gainDb = 10, current;
    float shown;
    int x = 14, y = 12;

    static Image LoadImage()
    {
        System.IO.Stream stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("mic.png");
        return stream == null ? null : Image.FromStream(stream);
    }

    static ComboBox Combo()
    {
        ComboBox c = new ComboBox();
        c.DropDownStyle = ComboBoxStyle.DropDownList;
        return c;
    }

    static CheckBox Check() { return new CheckBox(); }

    static TrackBar Slider(int min, int max, int value, int tick)
    {
        TrackBar t = new TrackBar();
        t.Minimum = min; t.Maximum = max; t.Value = value; t.TickFrequency = tick;
        return t;
    }

    void Add(Control c, int height)
    {
        c.SetBounds(x, y, 392, height);
        settings.Controls.Add(c);
        y += height + 4;
    }

    void Caption(string text)
    {
        Label l = new Label();
        l.Text = text;
        Add(l, 18);
    }

    public MainForm()
    {
        Text = "MicBoost";
        Font = new Font("Segoe UI", 9f);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(980, 670);
        DoubleBuffered = true;
        BackColor = Ui.Back;
        using (GraphicsPath p = Ui.Round(new RectangleF(0, 0, 980, 670), 14)) Region = new Region(p);

        side.SetBounds(1, 50, 139, 619);
        side.BackColor = Ui.Side;
        foreach (Canvas page in new Canvas[] { home, settings, about })
        {
            page.SetBounds(140, 50, 839, 619);
            page.BackColor = Ui.Back;
            Controls.Add(page);
        }
        Controls.Add(side);

        BuildSettings();
        LoadDevices();
        LoadSettings();
        Apply();
        status.Text = "Готов к работе";
        Dark(settings);
        ShowPage(0);

        EventHandler apply = delegate { Apply(); };
        foreach (TrackBar t in new TrackBar[] { gateLevel, eqLow, eqMid, eqHigh }) t.ValueChanged += apply;
        foreach (CheckBox c in new CheckBox[] { listen, mute, gate, ptt }) c.CheckedChanged += apply;
        effect.SelectedIndexChanged += apply;
        pttKey.SelectedIndexChanged += apply;
        mic.SelectionChangeCommitted += delegate { Restart(); };
        output.SelectionChangeCommitted += delegate { Restart(); };
        phones.SelectionChangeCommitted += delegate { Restart(); };
        status.TextChanged += delegate { home.Invalidate(); };
        testButton.Click += delegate
        {
            if (!running) StartAudio();
            if (engine.CanTest) engine.StartTest();
            else if (!failed) status.Text = "Для теста нужны наушники, отличные от вывода для игр.";
        };

        side.Paint += PaintSide;
        side.MouseDown += delegate(object s, MouseEventArgs e)
        {
            int index = (e.Y - 48) / 122;
            if (e.Y >= 48 && index < 3) ShowPage(index);
        };
        home.Paint += PaintHome;
        home.MouseDown += HomeDown;
        home.MouseMove += delegate(object s, MouseEventArgs e)
        {
            if (dragging) SetGain(e.X);
            home.Cursor = SliderArea.Contains(e.Location) || ToggleCard.Contains(e.Location)
                || AdvancedCard.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
        };
        home.MouseUp += delegate { dragging = false; };
        about.Paint += PaintAbout;

        Icon = MakeIcon();
        icon.Icon = Icon;
        icon.Text = "MicBoost";
        icon.DoubleClick += delegate
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            icon.Visible = false;
        };
        Resize += delegate
        {
            if (WindowState == FormWindowState.Minimized && tray.Checked) { icon.Visible = true; Hide(); }
        };

        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        timer.Interval = 50;
        timer.Tick += delegate
        {
            shown = Math.Max(engine.Level, shown * 0.85f);
            home.Invalidate(MeterCard);
            int s = engine.TestState;
            testButton.Text = s == 1 ? "Идёт запись, говорите..." : s == 2 ? "Воспроизведение..." : "Записать 5 секунд и прослушать";
        };
        timer.Start();
        FormClosing += delegate { SaveSettings(); engine.Stop(); icon.Dispose(); };
    }

    void BuildSettings()
    {
        Caption("Микрофон:"); Add(mic, 26);
        Caption("Вывод для игр (CABLE Input):"); Add(output, 26);
        Caption("Наушники:"); Add(phones, 26);
        listen.Text = "Слушать себя (лучше в наушниках)"; Add(listen, 24);
        Caption("Эффект голоса:"); Add(effect, 26);
        effect.Items.AddRange(new object[] { "Без эффекта", "Низкий голос", "Робот", "Рация", "Эхо", "Моложе (20-25 лет)" });
        effect.SelectedIndex = 0;
        mute.Text = "Выключить микрофон (Ctrl+Alt+M)"; Add(mute, 24);
        tray.Text = "Сворачивать в трей"; tray.Checked = true; Add(tray, 24);
        testButton.Text = "Записать 5 секунд и прослушать"; Add(testButton, 34);
        Add(status, 36);

        x = 434; y = 12;
        gate.Text = "Шумоподавление"; Add(gate, 24);
        Add(gateText, 18); Add(gateLevel, 45);
        ptt.Text = "Говорить только при зажатой клавише"; Add(ptt, 24);
        pttKey.Items.AddRange(new object[] { "V", "T", "Caps Lock", "Мышь: боковая 1", "Мышь: боковая 2", "Левый Alt" });
        pttKey.SelectedIndex = 0; Add(pttKey, 26);
        Add(eqText, 18);
        Caption("Низкие:"); Add(eqLow, 45);
        Caption("Средние:"); Add(eqMid, 45);
        Caption("Высокие:"); Add(eqHigh, 45);
    }

    void ShowPage(int index)
    {
        current = index;
        home.Visible = index == 0;
        settings.Visible = index == 1;
        about.Visible = index == 2;
        side.Invalidate();
    }

    void PaintSide(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Ui.Smooth(g);
        string[] glyphs = { "\uE80F", "\uE713", "\uE946" };
        string[] names = { "Главная", "Настройки", "О программе" };
        for (int i = 0; i < 3; i++)
        {
            int top = 48 + i * 122;
            bool on = i == current;
            if (on)
            {
                Ui.Box(g, new RectangleF(9, top, 122, 106), 10, Color.FromArgb(52, 38, 92), Color.FromArgb(80, 56, 140));
                using (SolidBrush b = new SolidBrush(Ui.Accent)) g.FillRectangle(b, 9, top + 8, 5, 90);
            }
            Color color = on ? Color.White : Ui.Soft;
            Ui.Centered(g, glyphs[i], Ui.Icons, 34, color, new RectangleF(9, top + 16, 122, 46));
            Ui.Centered(g, names[i], "Segoe UI", 16, color, new RectangleF(0, top + 68, 139, 28));
        }
    }

    void PaintHome(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Ui.Smooth(g);

        // microphone picture, embedded into the exe by build.bat
        if (micImage != null)
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(micImage, new Rectangle(15, 4, 265, 194));
        }

        Ui.Text(g, "MicBoost", 58, FontStyle.Bold, Color.White, 300, 34);
        Ui.Text(g, "Усиливайте звук вашего микрофона", 23, FontStyle.Regular, Ui.Soft, 308, 112);
        Ui.Text(g, "для чистого и громкого голоса!", 23, FontStyle.Regular, Ui.Soft, 308, 142);

        // gain card
        Ui.Box(g, new RectangleF(23, 208, 795, 152), 16, Ui.Card, Ui.Line);
        using (SolidBrush b = new SolidBrush(Ui.Soft))
        {
            g.FillRectangle(b, 46, 248, 6, 10);
            g.FillRectangle(b, 56, 240, 6, 18);
            g.FillRectangle(b, 66, 231, 6, 27);
        }
        Ui.Text(g, "Усиление микрофона", 21, FontStyle.Bold, Color.White, 88, 230);
        float knob = 45 + 553f * gainDb / MaxDb;
        Ui.Box(g, new RectangleF(45, 285, 553, 12), 6, Ui.Line, Ui.Line);
        using (LinearGradientBrush b = new LinearGradientBrush(new Rectangle(44, 285, 556, 12),
            Color.FromArgb(95, 70, 250), Ui.Accent, 0f))
        using (GraphicsPath p = Ui.Round(new RectangleF(45, 285, Math.Max(12, knob - 45), 12), 6))
            g.FillPath(b, p);
        using (SolidBrush b = new SolidBrush(Ui.Accent))
        using (Pen pen = new Pen(Color.White, 3))
        {
            g.FillEllipse(b, knob - 16, 275, 32, 32);
            g.DrawEllipse(pen, knob - 16, 275, 32, 32);
        }
        Ui.Text(g, "0 дБ", 16, FontStyle.Regular, Ui.Soft, 40, 320);
        Ui.Text(g, "+" + MaxDb + " дБ", 16, FontStyle.Regular, Ui.Soft, 555, 320);
        Ui.Box(g, new RectangleF(641, 252, 161, 67), 12, Ui.Card, Ui.Accent);
        Ui.Centered(g, "+" + gainDb + " дБ", "Segoe UI", 28, Color.White, new RectangleF(641, 252, 161, 67));

        // on/off card
        Ui.Box(g, ToggleCard, 16, Ui.Card, Ui.Line);
        if (running)
            for (int r = 38; r > 14; r -= 6)
                using (SolidBrush glow = new SolidBrush(Color.FromArgb(18, Ui.Accent)))
                    g.FillEllipse(glow, 80 - r, 425 - r, r * 2, r * 2);
        Ui.Centered(g, "\uE7E8", Ui.Icons, 42, running ? Color.FromArgb(215, 190, 255) : Ui.Soft, new RectangleF(48, 394, 64, 62));
        Ui.Text(g, "Включить усиление", 21, FontStyle.Bold, Color.White, 128, 398);
        Ui.Text(g, "Активируйте, чтобы усилить микрофон", 16, FontStyle.Regular, Ui.Soft, 128, 429);
        Color track = running ? Ui.Accent : Ui.Line;
        Ui.Box(g, new RectangleF(709, 401, 86, 46), 23, track, track);
        g.FillEllipse(Brushes.White, running ? 753 : 713, 405, 38, 38);

        // level meter
        Ui.Box(g, MeterCard, 14, Ui.Card, Ui.Line);
        int[] wave = { 14, 28, 46, 30, 36, 10 };
        using (SolidBrush b = new SolidBrush(Ui.Green))
            for (int i = 0; i < wave.Length; i++) g.FillRectangle(b, 50 + i * 9, 534 - wave[i] / 2, 5, wave[i]);
        Ui.Text(g, "Уровень микрофона:", 16, FontStyle.Regular, Color.White, 112, 501);
        int lit = (int)Math.Round(Math.Sqrt(Math.Min(1f, shown)) * 22);
        for (int i = 0; i < 22; i++)
        {
            Color color = i < lit ? Ui.Green : Ui.Line;
            Ui.Box(g, new RectangleF(114 + i * 17, 536, 11, 28), 4, color, color);
        }

        Ui.Box(g, AdvancedCard, 14, Ui.Card, Ui.Line);
        Ui.Centered(g, "\uE713", Ui.Icons, 36, Color.White, new RectangleF(575, 504, 60, 60));
        Ui.Text(g, "Расширенные", 18, FontStyle.Regular, Color.White, 651, 508);
        Ui.Text(g, "настройки", 18, FontStyle.Regular, Color.White, 651, 533);

        using (SolidBrush dot = new SolidBrush(failed ? Color.OrangeRed : Ui.Green))
            g.FillEllipse(dot, 27, 593, 13, 13);
        Ui.Text(g, status.Text, 15, FontStyle.Regular, Ui.Soft, 48, 589);
    }

    void HomeDown(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (SliderArea.Contains(e.Location)) { dragging = true; SetGain(e.X); }
        else if (ToggleCard.Contains(e.Location)) { if (running) StopAudio(); else StartAudio(); }
        else if (AdvancedCard.Contains(e.Location)) ShowPage(1);
    }

    void SetGain(int mouseX)
    {
        gainDb = Math.Max(0, Math.Min(MaxDb, (int)Math.Round((mouseX - 45) * MaxDb / 553.0)));
        engine.Gain = Db(gainDb);
        home.Invalidate();
    }

    void PaintAbout(object sender, PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        Ui.Smooth(g);
        Ui.Text(g, "MicBoost", 40, FontStyle.Bold, Color.White, 40, 40);
        string[] lines = {
            "Усиление микрофона, прослушивание и эффекты голоса.",
            "Для игр: установите VB-CABLE, выберите в настройках CABLE Input,",
            "а в игре микрофон CABLE Output.",
            "Ctrl+Alt+M: выключить или включить микрофон."
        };
        for (int i = 0; i < lines.Length; i++) Ui.Text(g, lines[i], 18, FontStyle.Regular, Ui.Soft, 42, 120 + i * 34);
    }

    // window frame and title bar (the window has no system border)
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        Graphics g = e.Graphics;
        Ui.Smooth(g);
        Ui.Centered(g, "\uE720", Ui.Icons, 28, Color.FromArgb(200, 130, 255), new RectangleF(24, 6, 40, 40));
        Ui.Text(g, "MicBoost", 19, FontStyle.Regular, Color.White, 74, 12);
        Ui.Centered(g, "\uE921", Ui.Icons, 13, Ui.Soft, MinButton);
        Ui.Centered(g, "\uE8BB", Ui.Icons, 13, Ui.Soft, CloseButton);
        using (GraphicsPath p = Ui.Round(new RectangleF(0, 0, 979, 669), 14))
        using (LinearGradientBrush edge = new LinearGradientBrush(new Rectangle(0, 0, 980, 670),
            Color.FromArgb(175, 60, 255), Color.FromArgb(70, 90, 240), 25f))
        using (Pen pen = new Pen(edge, 2))
            g.DrawPath(pen, p);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (CloseButton.Contains(e.Location)) Close();
        else if (MinButton.Contains(e.Location)) WindowState = FormWindowState.Minimized;
        else if (e.Y < 50)
        {
            ReleaseCapture();
            SendMessage(Handle, 0xA1, (IntPtr)2, IntPtr.Zero);   // drag the window
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams p = base.CreateParams;
            p.Style |= 0x20000;   // allow minimizing from the taskbar
            return p;
        }
    }

    void Apply()
    {
        engine.Gain = Db(gainDb);
        engine.Listen = listen.Checked;
        engine.Muted = mute.Checked;
        engine.Effect = effect.SelectedIndex;
        engine.GateThreshold = gate.Checked ? gateLevel.Value / 1000f : 0f;
        engine.PttKey = ptt.Checked ? PttKeys[pttKey.SelectedIndex] : 0;
        engine.EqLow = Db(eqLow.Value);
        engine.EqMid = Db(eqMid.Value);
        engine.EqHigh = Db(eqHigh.Value);
        gateText.Text = "Порог шума: " + gateLevel.Value + " (выше = режет сильнее)";
        eqText.Text = "Эквалайзер: " + eqLow.Value + " / " + eqMid.Value + " / " + eqHigh.Value + " дБ";
    }

    static float Db(int value) { return (float)Math.Pow(10, value / 20.0); }

    void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile));
            File.WriteAllLines(SettingsFile, new string[] {
                "mic=" + mic.Text, "output=" + output.Text, "phones=" + phones.Text,
                "gainDb=" + gainDb, "effect=" + effect.SelectedIndex, "listen=" + listen.Checked,
                "gate=" + gate.Checked, "gateLevel=" + gateLevel.Value,
                "ptt=" + ptt.Checked, "pttKey=" + pttKey.SelectedIndex,
                "eqLow=" + eqLow.Value, "eqMid=" + eqMid.Value, "eqHigh=" + eqHigh.Value,
                "tray=" + tray.Checked
            });
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFile)) return;
            foreach (string line in File.ReadAllLines(SettingsFile))
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string key = line.Substring(0, eq), v = line.Substring(eq + 1);
                switch (key)
                {
                    case "mic": Select(mic, v); break;
                    case "output": Select(output, v); break;
                    case "phones": Select(phones, v); break;
                    case "gainDb":
                        int db;
                        if (int.TryParse(v, out db)) gainDb = Math.Max(0, Math.Min(MaxDb, db));
                        break;
                    case "gateLevel": Set(gateLevel, v); break;
                    case "eqLow": Set(eqLow, v); break;
                    case "eqMid": Set(eqMid, v); break;
                    case "eqHigh": Set(eqHigh, v); break;
                    case "effect": Index(effect, v); break;
                    case "pttKey": Index(pttKey, v); break;
                    case "listen": listen.Checked = v == "True"; break;
                    case "gate": gate.Checked = v == "True"; break;
                    case "ptt": ptt.Checked = v == "True"; break;
                    case "tray": tray.Checked = v == "True"; break;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static void Select(ComboBox c, string name)
    {
        int i = c.Items.IndexOf(name);
        if (i >= 0) c.SelectedIndex = i;
    }

    static void Index(ComboBox c, string v)
    {
        int i;
        if (int.TryParse(v, out i) && i >= 0 && i < c.Items.Count) c.SelectedIndex = i;
    }

    static void Set(TrackBar t, string v)
    {
        int i;
        if (int.TryParse(v, out i)) t.Value = Math.Max(t.Minimum, Math.Min(t.Maximum, i));
    }

    void LoadDevices()
    {
        for (int i = 0; i < Winmm.waveInGetNumDevs(); i++)
        {
            Winmm.InCaps c;
            Winmm.waveInGetDevCaps((IntPtr)i, out c, Marshal.SizeOf(typeof(Winmm.InCaps)));
            mic.Items.Add(c.name);
        }
        output.Items.Add("(не выводить)");
        output.SelectedIndex = 0;
        for (int i = 0; i < Winmm.waveOutGetNumDevs(); i++)
        {
            Winmm.OutCaps c;
            Winmm.waveOutGetDevCaps((IntPtr)i, out c, Marshal.SizeOf(typeof(Winmm.OutCaps)));
            output.Items.Add(c.name);
            phones.Items.Add(c.name);
            if (c.name.StartsWith("CABLE Input")) output.SelectedIndex = i + 1;
        }
        if (mic.Items.Count > 0) mic.SelectedIndex = 0;
        if (phones.Items.Count > 0) phones.SelectedIndex = 0;
    }

    void StartAudio()
    {
        try
        {
            if (mic.SelectedIndex < 0) throw new Exception("Микрофон не найден.");
            int outId = output.SelectedIndex - 1;
            int monitorId = phones.SelectedIndex;
            if (monitorId == outId) monitorId = -1;
            engine.Start(mic.SelectedIndex, outId, monitorId);
            running = true;
            failed = false;
            status.Text = outId < 0 ? "Работает. Вывод в игры не выбран." : "Работает.";
        }
        catch (Exception e) { failed = true; status.Text = e.Message; }
        home.Invalidate();
    }

    void StopAudio()
    {
        engine.Stop();
        running = false;
        failed = false;
        status.Text = "Готов к работе";
        home.Invalidate();
    }

    void Restart()
    {
        if (!running) return;
        StopAudio();
        StartAudio();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotKey(Handle, 1, 0x1 | 0x2, (int)Keys.M);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x312) mute.Checked = !mute.Checked;   // WM_HOTKEY
        base.WndProc(ref m);
    }

    static void Dark(Control root)
    {
        root.BackColor = root is ComboBox || root is Button ? Color.FromArgb(38, 32, 64) : Ui.Back;
        root.ForeColor = Color.WhiteSmoke;
        Button b = root as Button;
        if (b != null) { b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderColor = Ui.Accent; }
        ComboBox c = root as ComboBox;
        if (c != null) c.FlatStyle = FlatStyle.Flat;
        foreach (Control child in root.Controls) Dark(child);
    }

    static Icon MakeIcon()
    {
        using (Bitmap bitmap = new Bitmap(32, 32))
        using (Graphics g = Graphics.FromImage(bitmap))
        using (Pen pen = new Pen(Color.White, 2))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.FillEllipse(Brushes.MediumSlateBlue, 0, 0, 31, 31);
            g.FillEllipse(Brushes.White, 12, 6, 8, 14);
            g.DrawArc(pen, 9, 10, 14, 14, 0, 180);
            g.DrawLine(pen, 16, 24, 16, 28);
            return Icon.FromHandle(bitmap.GetHicon());
        }
    }

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new MainForm());
    }
}