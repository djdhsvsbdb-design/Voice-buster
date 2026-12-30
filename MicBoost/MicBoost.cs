using System;
using System.Drawing;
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
    public volatile float Gain = 1f;
    public volatile int Effect = 0;
    public volatile float Level = 0f;
    public volatile bool Muted = false;

    IntPtr input;
    IntPtr[] headers = new IntPtr[8];
    Output main, monitor;
    Thread thread;
    volatile bool running;
    AutoResetEvent ready = new AutoResetEvent(false);

    const int Window = 1440;
    float[] ring = new float[8192];
    float[] echo = new float[12000];
    int ringPos, echoPos;
    double delay, phase;
    float low, high, prev;

    public void Start(int inDevice, int outDevice, int monitorDevice)
    {
        Winmm.WaveFormat f = Winmm.Format();
        const int CallbackEvent = 0x50000;
        if (Winmm.waveInOpen(out input, inDevice, ref f, ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent) != 0)
            throw new Exception("Не удалось открыть микрофон. Проверьте доступ к микрофону в параметрах Windows.");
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
                if (monitor != null) monitor.Write(buffer);
                Winmm.waveInAddBuffer(input, p, Winmm.HdrSize);
                next = (next + 1) % headers.Length;
            }
        }
    }

    void Process(short[] b)
    {
        float peak = 0f;
        for (int i = 0; i < b.Length; i++)
        {
            float x = b[i] / 32768f;
            switch (Effect)
            {
                case 1: x = Shift(x, 0.75); break;
                case 2: // robot
                    phase += 2 * Math.PI * 60 / 48000;
                    if (phase > 2 * Math.PI) phase -= 2 * Math.PI;
                    x *= (float)Math.Sin(phase) * 1.4f;
                    break;
                case 3: // radio: band pass + mild distortion
                    low += 0.33f * (x - low);
                    high = 0.96f * (high + low - prev);
                    prev = low;
                    x = (float)Math.Tanh(high * 3f) * 0.6f;
                    break;
                case 5: x = Shift(x, 1.1); break;   // young adult, 20-25
                case 4: // echo
                    x += echo[echoPos] * 0.45f;
                    echo[echoPos] = x;
                    echoPos = (echoPos + 1) % echo.Length;
                    break;
            }
            x *= Gain;
            // soft limiter: loud peaks are rounded off instead of clipping
            float a = Math.Abs(x);
            if (a > 0.8f) x = Math.Sign(x) * (0.8f + 0.2f * (float)Math.Tanh((a - 0.8f) / 0.2f));
            if (Muted) x = 0f;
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
        Level = 0f;
    }
}

class MainForm : Form
{
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, int mods, int key);

    Engine engine = new Engine();
    ComboBox mic = Combo(), output = Combo(), phones = Combo(), effect = Combo();
    TrackBar gain = new TrackBar();
    Label gainText = new Label(), status = new Label();
    CheckBox listen = new CheckBox(), mute = new CheckBox();
    Button start = new Button();
    ProgressBar meter = new ProgressBar();
    bool running;
    int y = 12;

    static ComboBox Combo()
    {
        ComboBox c = new ComboBox();
        c.DropDownStyle = ComboBoxStyle.DropDownList;
        return c;
    }

    void Add(Control c, int height)
    {
        c.SetBounds(14, y, 392, height);
        Controls.Add(c);
        y += height + 6;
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
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(420, 520);

        Caption("Микрофон:"); Add(mic, 26);
        Caption("Вывод для игр (CABLE Input):"); Add(output, 26);
        Caption("Наушники для прослушивания:"); Add(phones, 26);
        listen.Text = "Слушать себя (лучше в наушниках)"; Add(listen, 24);
        Add(gainText, 18);
        gain.Minimum = 0; gain.Maximum = 500; gain.Value = 100; gain.TickFrequency = 50; Add(gain, 45);
        Caption("Эффект голоса:"); Add(effect, 26);
        effect.Items.AddRange(new object[] { "Без эффекта", "Низкий голос", "Робот", "Рация", "Эхо", "Моложе (20-25 лет)" });
        effect.SelectedIndex = 0;
        mute.Text = "Выключить микрофон (Ctrl+Alt+M)"; Add(mute, 24);
        meter.Maximum = 100; Add(meter, 14);
        start.Text = "Старт"; Add(start, 34);
        Add(status, 36);
        LoadDevices();
        UpdateGain();

        gain.ValueChanged += delegate { UpdateGain(); };
        effect.SelectedIndexChanged += delegate { engine.Effect = effect.SelectedIndex; };
        mute.CheckedChanged += delegate { engine.Muted = mute.Checked; };
        listen.CheckedChanged += delegate { Restart(); };
        mic.SelectionChangeCommitted += delegate { Restart(); };
        output.SelectionChangeCommitted += delegate { Restart(); };
        phones.SelectionChangeCommitted += delegate { Restart(); };
        start.Click += delegate { if (running) StopAudio(); else StartAudio(); };

        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        timer.Interval = 50;
        timer.Tick += delegate { meter.Value = Math.Min(100, (int)(engine.Level * 100)); };
        timer.Start();
        FormClosing += delegate { engine.Stop(); };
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

    void UpdateGain()
    {
        engine.Gain = gain.Value / 100f;
        gainText.Text = "Громкость микрофона: " + gain.Value + "%";
    }

    void StartAudio()
    {
        try
        {
            if (mic.SelectedIndex < 0) throw new Exception("Микрофон не найден.");
            int outId = output.SelectedIndex - 1;
            int monitorId = listen.Checked ? phones.SelectedIndex : -1;
            if (monitorId == outId) monitorId = -1;
            engine.Start(mic.SelectedIndex, outId, monitorId);
            running = true;
            start.Text = "Стоп";
            status.Text = outId < 0 ? "Работает. Вывод в игры не выбран." : "Работает.";
        }
        catch (Exception e) { status.Text = e.Message; }
    }

    void StopAudio()
    {
        engine.Stop();
        running = false;
        start.Text = "Старт";
        status.Text = "Остановлено.";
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

    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.Run(new MainForm());
    }
}
