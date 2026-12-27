using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Media;
using System.Text.Json;

namespace SafarBusCompanion;

// All tunable numbers live in settings.json next to the exe; it is re-read when saved.
internal sealed class Settings
{
    public int SmoothN { get; set; } = 8;            // samples (0.1 s each) of smoothing

    // comfort limit ("Ok"), level where the penalty is at full strength ("Full"), m/s^2
    public double AccelOk { get; set; } = 1.5;
    public double AccelFull { get; set; } = 2.5;
    public double AccelRate { get; set; } = 6.0;     // points per second at full strength
    public double AccelCap { get; set; } = 8.0;      // max points per second

    public double BrakeOk { get; set; } = 2.5;
    public double BrakeFull { get; set; } = 5.0;
    public double BrakeRate { get; set; } = 4.0;
    public double BrakeCap { get; set; } = 12.0;

    public double LatOk { get; set; } = 1.7;
    public double LatFull { get; set; } = 5.0;
    public double LatRate { get; set; } = 7.5;
    public double LatCap { get; set; } = 15.0;

    // speeding: km/h over the route advisor limit
    public double SpeedTolKmh { get; set; } = 3.0;
    public double SpeedFullKmh { get; set; } = 20.0;
    public double SpeedRate { get; set; } = 3.0;
    public double SpeedCap { get; set; } = 6.0;

    public double LaunchSpeed { get; set; } = 3.0;   // m/s, ignore acceleration below this speed
    public double CalmGrace { get; set; } = 2.5;     // seconds of smooth driving before recovery
    public double RecoverRate { get; set; } = 0.7;   // points per second
    public double MinSpeed { get; set; } = 1.0;      // m/s, ignore standing still

    // trip mode
    public bool AutoTrip { get; set; } = true;            // start a trip when a GPS route appears
    public double MinTripMeters { get; set; } = 1000.0;   // shortest route that counts as a trip
    public double ArriveMeters { get; set; } = 100.0;     // stopped closer than this = arrived
    public double TimetableFactor { get; set; } = 1.15;   // planned time = first ETA * this
    public double LatePenaltyPerMin { get; set; } = 2.0;  // points per late minute
    public double LatePenaltyCap { get; set; } = 25.0;
    public double StopAllowanceMin { get; set; } = 3.0;   // free minutes of standing still per trip

    // bus stops
    public double DwellSeconds { get; set; } = 6.0;       // seconds stopped inside a stop to board passengers
    public int LeftBehindMin { get; set; } = 15;          // points lost when the doors close on boarding passengers
    public int LeftBehindMax { get; set; } = 20;
    public double PaxPaceMin { get; set; } = 0.5;         // seconds between two passengers
    public double PaxPaceMax { get; set; } = 2.3;
    public bool ManualBoarding { get; set; } = true;      // doors open only when you press Enter at a stop
    public double ScheduleKmh { get; set; } = 50.0;       // planned average speed between stops (km/h as the game shows it)
    public double TimeScale { get; set; } = 19.0;         // game time runs this many times faster than real time
    public double StopLateGraceMin { get; set; } = 1.0;   // minutes of lateness without penalty
    public double StopLatePenaltyPerMin { get; set; } = 1.5;
    public double StopLateCap { get; set; } = 8.0;        // max penalty per stop
    public double ApproachMeters { get; set; } = 500.0;   // "next stop" chime distance
    public bool Sounds { get; set; } = true;              // Windows sounds for stops and the line
    public int LatSmoothN { get; set; } = 3;              // shorter smoothing for turns (samples of 0.1 s)
    public bool UseYawRate { get; set; } = true;          // also estimate side acceleration from the yaw rate
    public bool BrakeNeedsPedal { get; set; } = true;     // hard braking only counts while the brake pedal is pressed
    public bool AccelNeedsPedal { get; set; } = true;     // hard acceleration only counts while the throttle is pressed
    public double PedalMin { get; set; } = 0.1;
    public int BoardMin { get; set; } = 3;
    public int BoardMax { get; set; } = 15;
    public int Capacity { get; set; } = 50;
    public double MissPenalty { get; set; } = 8.0;        // points per missed stop
    public double MissPenaltyCap { get; set; } = 40.0;
    public string[] MutedSounds { get; set; } = new[] { "door_open", "steps", "boarding", "closing", "enter", "served" };   // the bus mod has its own door sounds
    public double StopRadius { get; set; } = 25.0;        // meters, radius for newly marked stops
}

internal sealed class BusStop
{
    public string Name { get; set; } = "";
    public double X { get; set; }
    public double Z { get; set; }
    public double Radius { get; set; } = 25.0;
}

internal readonly record struct Frame(
    uint Seq, bool Paused, double Speed, double LinX, double LinZ,
    double NavDistance, double NavTime, double NavLimit, uint GameTime,
    double PosX, double PosZ, double Heading,
    double Throttle, double Brake, double AngVelY);

internal sealed class MainForm : Form
{
    // ---- shared memory layout (must match plugin/safarbus_plugin.cpp) ----
    private const string MapName = "SafarBusTelemetry";
    private const int MapSize = 128;
    private const uint Magic = 0x53425553;

    // ---- global hotkeys (work while the game has the focus) ----
    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const int WmHotkey = 0x0312;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private static string SettingsPath => Path.Combine(AppContext.BaseDirectory, "settings.json");
    private static string StopsPath => Path.Combine(AppContext.BaseDirectory, "stops.json");

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly Label _score = new();
    private readonly Label _status = new();
    private readonly Label _detail = new();
    private readonly Label _nav = new();
    private readonly Label _tripLine = new();
    private readonly Label _lastEvent = new();
    private readonly Label _stopsLine = new();
    private readonly Label _summary = new();
    private readonly Label _linesList = new();
    private readonly Button _tripBtn = new();
    private readonly byte[] _buf = new byte[MapSize];
    private readonly Queue<double> _alongWin = new();
    private readonly Queue<double> _latWin = new();
    private readonly Dictionary<string, (double Peak, double Lost)> _open = new();
    private readonly Dictionary<string, int> _tripEvents = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Random _rng = new();

    // line state
    private bool _lineActive;
    private bool _announced;
    private readonly List<double> _plan = new();
    private readonly List<string> _segLog = new();
    private uint _lineStartGame;
    private uint _arriveGame;
    private bool _arrivedMarked;
    private bool _boarding;
    private bool _enterWas;
    private bool _stepsPlaying;
    private int _alightTotal;
    private int _alightLeft;
    private int _boardTotal;
    private int _boardLeft;
    private int _boardedDone;
    private double _nextPax;
    private double _boardT;
    private double _lateTotal;
    private readonly Dictionary<string, SoundPlayer?> _sounds = new();
    private int _lineStart;
    private int _lineIndex;
    private int _lineServed;
    private int _lineMissed;
    private int _onBoard;
    private int _carried;
    private double _dwell;
    private bool _wasInside;
    private double _lineMoveTime;
    private double _lineScoreSum;

    private Settings _s = new();
    private List<BusStop> _stops = new();
    private DateTime _settingsStamp;
    private string _lineName = "";
    private double _nextSettingsCheck;

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private uint _lastSeq;
    private double _lastChange;
    private double _lastTick;
    private double _scoreValue = 100.0;
    private double _calm;
    private bool _stale = true;
    private Frame _f;
    private double _prevNav;
    private double _calPos;
    private double _calSpeed;
    private double _calLastX;
    private double _calLastZ;
    private bool _calHave;

    // trip state
    private bool _tripActive;
    private double _tripStartDist;
    private uint _tripStartGame;
    private double _tripPlannedMin;
    private double _tripMoveTime;
    private double _tripScoreSum;
    private double _tripMinDist;
    private uint _prevGame;
    private double _tripMoveGame;
    private double _tripStopGame;
    private double _tripStartReal;

    public MainForm()
    {
        Text = "SafarBus";
        TopMost = true;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ClientSize = new Size(340, 446);
        BackColor = Color.FromArgb(30, 30, 30);

        _score.Font = new Font("Segoe UI", 40, FontStyle.Bold);
        _score.ForeColor = Color.White;
        _score.TextAlign = ContentAlignment.MiddleCenter;
        _score.SetBounds(0, 4, 340, 88);
        _score.Text = "--";

        Style(_status, 92, 22, 11);
        Style(_detail, 114, 22, 10);
        Style(_nav, 136, 22, 10);
        Style(_tripLine, 158, 22, 10);
        Style(_lastEvent, 180, 24, 10);
        Style(_stopsLine, 204, 22, 10);
        Style(_summary, 228, 76, 9);
        Style(_linesList, 338, 104, 9);
        _linesList.TextAlign = ContentAlignment.TopCenter;
        Controls.Add(_linesList);

        _tripBtn.Text = "Start trip";
        _tripBtn.TabStop = false;
        _tripBtn.FlatStyle = FlatStyle.Flat;
        _tripBtn.BackColor = Color.FromArgb(60, 60, 60);
        _tripBtn.ForeColor = Color.White;
        _tripBtn.FlatAppearance.BorderColor = Color.Gray;
        _tripBtn.SetBounds(100, 306, 140, 26);
        _tripBtn.Click += (_, _) => OnTripButton();

        Controls.AddRange(new Control[] { _score, _status, _detail, _nav, _tripLine, _lastEvent, _stopsLine, _summary, _tripBtn });

        LoadSettings();
        LoadStops();
        RefreshLineList();
        _timer.Tick += OnTick;
        _timer.Start();
    }

    private static void Style(Label l, int y, int h, float size)
    {
        l.Font = new Font("Segoe UI", size);
        l.ForeColor = Color.Gainsboro;
        l.TextAlign = ContentAlignment.MiddleCenter;
        l.SetBounds(0, y, 340, h);
        l.Text = "";
    }

    private void SetStatus(string text, Color color)
    {
        _status.Text = text;
        _status.ForeColor = color;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotKey(Handle, 1, ModControl | ModAlt, (uint)Keys.M);   // mark a stop here
        RegisterHotKey(Handle, 3, ModControl | ModAlt, (uint)Keys.L);   // start / stop the line
        RegisterHotKey(Handle, 4, ModControl | ModAlt, (uint)Keys.N);   // skip the next stop
        RegisterHotKey(Handle, 2, ModControl | ModAlt, (uint)Keys.U);
        RegisterHotKey(Handle, 5, ModControl | ModAlt, (uint)Keys.S);          // save the current stops as a line
        RegisterHotKey(Handle, 6, ModControl | ModAlt, (uint)Keys.PageDown);   // next saved line
        RegisterHotKey(Handle, 7, ModControl | ModAlt, (uint)Keys.PageUp);     // previous saved line
        RegisterHotKey(Handle, 8, ModControl | ModAlt, (uint)Keys.J);          // new empty line
        RegisterHotKey(Handle, 9, ModControl | ModAlt, (uint)Keys.B);          // reverse the stops   // undo the last stop
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotKey(Handle, 1);
        UnregisterHotKey(Handle, 2);
        UnregisterHotKey(Handle, 3);
        UnregisterHotKey(Handle, 4);
        UnregisterHotKey(Handle, 5);
        UnregisterHotKey(Handle, 6);
        UnregisterHotKey(Handle, 7);
        UnregisterHotKey(Handle, 8);
        UnregisterHotKey(Handle, 9);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotkey)
        {
            int id = m.WParam.ToInt32();
            if (id == 1)
            {
                MarkStop();
            }
            else if (id == 3)
            {
                ToggleLine();
            }
            else if (id == 4)
            {
                SkipStop();
            }
            else if (id == 2)
            {
                UndoStop();
            }
            else if (id == 5)
            {
                SaveLine();
            }
            else if (id == 6)
            {
                CycleLine(1);
            }
            else if (id == 7)
            {
                CycleLine(-1);
            }
            else if (id == 8)
            {
                NewLine();
            }
            else if (id == 9)
            {
                ReverseLine();
            }
        }
        base.WndProc(ref m);
    }

    private void LoadSettings()
    {
        try
        {
            string path = SettingsPath;
            if (!File.Exists(path))
            {
                File.WriteAllText(path, JsonSerializer.Serialize(_s, JsonOpts));
            }
            DateTime stamp = File.GetLastWriteTimeUtc(path);
            if (stamp == _settingsStamp)
            {
                return;
            }
            var loaded = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path));
            if (loaded != null)
            {
                _s = loaded;
            }
            _settingsStamp = stamp;
        }
        catch (Exception)
        {
            // keep the previous settings; will retry on the next check
        }
    }

    private void LoadStops()
    {
        try
        {
            if (File.Exists(StopsPath))
            {
                var loaded = JsonSerializer.Deserialize<List<BusStop>>(File.ReadAllText(StopsPath));
                if (loaded != null)
                {
                    _stops = loaded;
                }
            }
        }
        catch (Exception)
        {
            // keep the empty list
        }
    }

    private void SaveStops()
    {
        try
        {
            File.WriteAllText(StopsPath, JsonSerializer.Serialize(_stops, JsonOpts));
        }
        catch (Exception)
        {
            // best effort
        }
    }

    private void MarkStop()
    {
        if (_stale)
        {
            _lastEvent.Text = "no game data - cannot mark a stop";
            return;
        }
        var st = new BusStop { Name = $"Stop {_stops.Count + 1}", X = _f.PosX, Z = _f.PosZ, Radius = _s.StopRadius };
        _stops.Add(st);
        SaveStops();
        _lastEvent.Text = $"marked {st.Name}  ({_stops.Count} stops)";
    }

    private void UndoStop()
    {
        if (_stops.Count == 0)
        {
            _lastEvent.Text = "no stops to remove";
            return;
        }
        string name = _stops[^1].Name;
        _stops.RemoveAt(_stops.Count - 1);
        SaveStops();
        _lastEvent.Text = $"removed {name}  ({_stops.Count} stops)";
    }

    private void ResetSession()
    {
        _scoreValue = 100.0;
        _calm = 0;
        _alongWin.Clear();
        _latWin.Clear();
        _open.Clear();
        _lastEvent.Text = "";
        _tripActive = false;
        _tripBtn.Text = "Start trip";
        _tripLine.Text = "";
        _prevNav = 0;
        _lineActive = false;
        _scoreValue = 100.0;
        _stale = false;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Min(Math.Max(now - _lastTick, 0.0), 0.5);
        _lastTick = now;

        if (now >= _nextSettingsCheck)
        {
            _nextSettingsCheck = now + 1.0;
            LoadSettings();
        }

        PollEnter();
        if (!TryRead(out Frame f))
        {
            _stale = true;
            SetStatus("Waiting for the game...", Color.Gray);
            return;
        }
        if (f.Seq != _lastSeq)
        {
            _lastSeq = f.Seq;
            _lastChange = now;
        }
        if (now - _lastChange > 2.0)
        {
            _stale = true;
            SetStatus("No data (game closed?)", Color.Gray);
            return;
        }
        if (f.Paused)
        {
            _alongWin.Clear();
            _latWin.Clear();
            SetStatus("Paused", Color.Gold);
            return;
        }
        if (_stale)
        {
            ResetSession();
        }
        Step(dt, f);
    }

    private bool TryRead(out Frame f)
    {
        f = default;
        try
        {
            if (_view == null)
            {
                _mmf = MemoryMappedFile.OpenExisting(MapName, MemoryMappedFileRights.Read);
                _view = _mmf.CreateViewAccessor(0, MapSize, MemoryMappedFileAccess.Read);
            }
            _view.ReadArray(0, _buf, 0, MapSize);
        }
        catch (Exception)
        {
            CloseMap();
            return false;
        }
        if (BitConverter.ToUInt32(_buf, 0) != Magic || BitConverter.ToUInt32(_buf, 4) != 1)
        {
            return false;
        }
        f = new Frame(
            BitConverter.ToUInt32(_buf, 8),
            BitConverter.ToUInt32(_buf, 12) != 0,
            BitConverter.ToSingle(_buf, 16),
            BitConverter.ToSingle(_buf, 20),
            BitConverter.ToSingle(_buf, 28),
            BitConverter.ToSingle(_buf, 44),
            BitConverter.ToSingle(_buf, 48),
            BitConverter.ToSingle(_buf, 52),
            BitConverter.ToUInt32(_buf, 56),
            BitConverter.ToDouble(_buf, 64),
            BitConverter.ToDouble(_buf, 80),
            BitConverter.ToSingle(_buf, 88),
            BitConverter.ToSingle(_buf, 96),
            BitConverter.ToSingle(_buf, 100),
            BitConverter.ToSingle(_buf, 112));
        return true;
    }

    private static void Push(Queue<double> q, double v, int n)
    {
        q.Enqueue(v);
        while (q.Count > Math.Max(n, 1))
        {
            q.Dequeue();
        }
    }

    // how far past the comfort limit: 0 at "ok", 1 at "full"
    private static double Level(double value, double ok, double full)
    {
        return (value - ok) / Math.Max(full - ok, 0.1);
    }

    // One comfort factor: returns the points lost during this tick and tracks the running event.
    private double Apply(string name, double e, double rate, double cap, double dt)
    {
        if (e > 0)
        {
            double lost = Math.Min(rate * e * e, cap) * dt;
            _open.TryGetValue(name, out var st);
            _open[name] = (Math.Max(st.Peak, e), st.Lost + lost);
            return lost;
        }
        if (_open.TryGetValue(name, out var done))
        {
            if (done.Lost >= 1.0)
            {
                _lastEvent.Text = $"-{done.Lost:0} pts   {name}";
                if (_lineActive)
                {
                    _tripEvents[name] = _tripEvents.GetValueOrDefault(name) + 1;
                }
                if (_tripActive)
                {
                    _tripEvents[name] = _tripEvents.GetValueOrDefault(name) + 1;
                }
            }
            _open.Remove(name);
        }
        return 0;
    }

    private void OnTripButton()
    {
        if (_tripActive)
        {
            FinishTrip(false);
        }
        else
        {
            StartTrip();
        }
    }

    private void StartTrip()
    {
        Frame f = _f;
        if (_stale || f.NavDistance < _s.MinTripMeters)
        {
            _summary.Text = "Set a GPS route first (at least 1 km).";
            return;
        }
        _tripActive = true;
        _tripStartDist = f.NavDistance;
        _tripStartGame = f.GameTime;
        _tripPlannedMin = f.NavTime / 60.0 * _s.TimetableFactor;
        _tripMoveTime = 0;
        _tripScoreSum = 0;
        _tripMinDist = f.NavDistance;
        _prevGame = f.GameTime;
        _tripMoveGame = 0;
        _tripStopGame = 0;
        _tripStartReal = _clock.Elapsed.TotalSeconds;
        _tripEvents.Clear();
        _scoreValue = 100.0;   // new passengers
        _calm = 0;
        _summary.Text = "";
        _lastEvent.Text = "";
        _tripBtn.Text = "End trip";
    }

    private void FinishTrip(bool arrived)
    {
        _tripActive = false;
        _tripBtn.Text = "Start trip";
        _tripLine.Text = "";
        Frame f = _f;

        double elapsedMin = Math.Max(0.0, (double)(int)(f.GameTime - _tripStartGame));
        double avg = _tripMoveTime > 1.0 ? _tripScoreSum / _tripMoveTime : _scoreValue;
        double effMin = _tripMoveGame + Math.Max(0.0, _tripStopGame - _s.StopAllowanceMin);
        double lateMin = Math.Max(0.0, effMin - _tripPlannedMin);
        double penalty = Math.Min(lateMin * _s.LatePenaltyPerMin, _s.LatePenaltyCap);
        double final = Math.Clamp(avg - penalty, 0.0, 100.0);
        int stars = final >= 90 ? 5 : final >= 75 ? 4 : final >= 60 ? 3 : final >= 40 ? 2 : 1;
        double remaining = arrived ? 0.0 : (f.NavDistance > 0 ? f.NavDistance : _tripMinDist);
        double km = Math.Max(0.0, _tripStartDist - remaining) / 1000.0;
        string starText = new string('\u2605', stars) + new string('\u2606', 5 - stars);
        string events = _tripEvents.Count == 0
            ? "no comfort problems"
            : string.Join(", ", _tripEvents.Select(kv => $"{kv.Key} x{kv.Value}"));

        _summary.Text = string.Format(Inv,
            "{0}: score {1:0}  {2}\ncomfort {3:0}, late {4:0} min (-{5:0})\n{6:0.0} km  {7:0} min (go {9:0} / stop {10:0})\n{8}",
            arrived ? "Trip finished" : "Trip ended", final, starText, avg, lateMin, penalty, km, elapsedMin, events,
            _tripMoveGame, _tripStopGame);

        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "trips-v2.csv");
            if (!File.Exists(path))
            {
                File.WriteAllText(path, "time,arrived,km,game_min,planned_min,late_min,comfort,final,stars,events,move_min,stop_min,real_sec\n");
            }
            File.AppendAllText(path, string.Format(Inv,
                "{0:s},{1},{2:0.0},{3:0},{4:0},{5:0},{6:0},{7:0},{8},\"{9}\",{10:0},{11:0},{12:0}\n",
                DateTime.Now, arrived, km, elapsedMin, _tripPlannedMin, lateMin, avg, final, stars, events,
                _tripMoveGame, _tripStopGame, _clock.Elapsed.TotalSeconds - _tripStartReal));
        }
        catch (Exception)
        {
            // history is optional
        }
    }

    private void TripTick(double dt, Frame f, double absSpeed, bool moving)
    {
        var s = _s;
        if (moving && dt > 0)
        {
            _tripMoveTime += dt;
            _tripScoreSum += _scoreValue * dt;
        }
        if (f.NavDistance > 0)
        {
            _tripMinDist = Math.Min(_tripMinDist, f.NavDistance);
        }

        uint g = f.GameTime;
        if (_prevGame != 0 && g >= _prevGame)
        {
            int dg = (int)(g - _prevGame);
            if (moving)
            {
                _tripMoveGame += dg;
            }
            else
            {
                _tripStopGame += dg;
            }
        }
        _prevGame = g;

        bool arrived = (f.NavDistance > 0 && f.NavDistance < s.ArriveMeters && absSpeed < s.MinSpeed)
                    || (f.NavDistance <= 0 && _tripMinDist < s.ArriveMeters * 15.0);
        if (arrived)
        {
            FinishTrip(true);
            return;
        }

        double elapsed = Math.Max(0.0, (double)(int)(f.GameTime - _tripStartGame));
        double pct = (_tripStartDist > 0 && f.NavDistance > 0)
            ? Math.Clamp(1.0 - f.NavDistance / _tripStartDist, 0.0, 1.0) * 100.0
            : 0.0;
        string timing;
        if (f.NavDistance > 0)
        {
            double predicted = elapsed + f.NavTime / 60.0;
            double diff = predicted - _tripPlannedMin;
            timing = diff <= 0 ? "on time" : string.Format(Inv, "late ~{0:0} min", diff);
        }
        else
        {
            timing = "route lost";
        }
        _tripLine.Text = string.Format(Inv,
            "trip {0:0}%   {1:0}/{2:0} min   {3}", pct, elapsed, _tripPlannedMin, timing);
    }

    // plays sounds\<name>.wav next to the exe, or the Windows sound if the file is missing
    private bool IsMuted(string name)
    {
        return Array.IndexOf(_s.MutedSounds ?? Array.Empty<string>(), name) >= 0;
    }

    private void Play(string name, SystemSound? fallback)
    {
        if (IsMuted(name))
        {
            return;
        }
        PlayCore(name, fallback);
    }

    private void PlayCore(string name, SystemSound? fallback)
    {
        if (!_s.Sounds)
        {
            return;
        }
        try
        {
            if (!_sounds.TryGetValue(name, out var sp))
            {
                string path = Path.Combine(AppContext.BaseDirectory, "sounds", name + ".wav");
                sp = File.Exists(path) ? new SoundPlayer(path) : null;
                sp?.Load();
                _sounds[name] = sp;
            }
            if (sp != null)
            {
                sp.Play();
            }
            else
            {
                fallback?.Play();
            }
        }
        catch (Exception)
        {
            fallback?.Play();
        }
    }

    private void StopSound(string name)
    {
        try
        {
            if (_sounds.TryGetValue(name, out var sp) && sp != null)
            {
                sp.Stop();
            }
        }
        catch (Exception)
        {
            // ignore
        }
    }

    // planned minutes (game time) since the line start for every stop from "start" on
    private void BuildPlan(int start)
    {
        _plan.Clear();
        for (int i = 0; i < _stops.Count; i++)
        {
            if (i <= start)
            {
                _plan.Add(0.0);
                continue;
            }
            double dx = _stops[i].X - _stops[i - 1].X;
            double dz = _stops[i].Z - _stops[i - 1].Z;
            double dWorld = Math.Sqrt(dx * dx + dz * dz);
            double travelMin = dWorld * _s.TimeScale / 1000.0 / Math.Max(_s.ScheduleKmh, 5.0) * 60.0;
            double dwellMin = _s.DwellSeconds * _s.TimeScale / 60.0;
            _plan.Add(_plan[i - 1] + dwellMin + travelMin);
        }
    }

    private string DueText()
    {
        if (_lineIndex <= _lineStart || _lineIndex >= _plan.Count)
        {
            return "";
        }
        double left = _plan[_lineIndex] - (double)(int)(_f.GameTime - _lineStartGame);
        return left >= 0
            ? string.Format(Inv, "  due {0:0} min", left)
            : string.Format(Inv, "  late {0:0} min", -left);
    }

    private static bool IsGameForeground()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero)
            {
                return false;
            }
            GetWindowThreadProcessId(h, out uint pid);
            using var p = Process.GetProcessById((int)pid);
            return string.Equals(p.ProcessName, "eurotrucks2", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private double DistTo(BusStop st)
    {
        double dx = _f.PosX - st.X;
        double dz = _f.PosZ - st.Z;
        return Math.Sqrt(dx * dx + dz * dz);
    }

    private bool ScoringActive()
    {
        return _tripActive || (_lineActive && _onBoard > 0);
    }

    private void PollEnter()
    {
        short st = GetAsyncKeyState(0x0D);
        bool down = (st & 0x8000) != 0;
        bool pressed = (st & 0x0001) != 0 || (down && !_enterWas);
        _enterWas = down;
        if (pressed && !_stale && IsGameForeground())
        {
            OnEnterKey();
        }
    }

    private void OnEnterKey()
    {
        if (!_lineActive)
        {
            if (_stops.Count < 2)
            {
                _summary.Text = "Mark at least 2 stops first (Ctrl+Alt+M).";
                return;
            }
            BusStop? near = null;
            double nd = double.MaxValue;
            foreach (var st in _stops)
            {
                double d = DistTo(st);
                if (d < nd)
                {
                    nd = d;
                    near = st;
                }
            }
            if (near == null || nd > near.Radius || Math.Abs(_f.Speed) >= _s.MinSpeed)
            {
                _lastEvent.Text = "stop inside a bus stop, then press Enter";
                return;
            }
            ToggleLine();
            if (_lineActive)
            {
                BeginBoarding();
            }
            return;
        }
        BeginBoarding();
    }

    private void BeginBoardingOld()
    {
        if (!_lineActive || _lineIndex >= _stops.Count || _boarding)
        {
            return;
        }
        var st = _stops[_lineIndex];
        if (DistTo(st) > st.Radius || Math.Abs(_f.Speed) >= _s.MinSpeed)
        {
            _lastEvent.Text = "stop inside the bus stop first";
            return;
        }
        _boarding = true;
        _dwell = 0;
        if (!_arrivedMarked)
        {
            _arrivedMarked = true;
            _arriveGame = _f.GameTime;
        }
        Play("boarding", null);
    }

    private void PlayLoop(string name)
    {
        if (IsMuted(name))
        {
            return;
        }
        PlayLoopCore(name);
    }

    private void PlayLoopCore(string name)
    {
        if (!_s.Sounds)
        {
            return;
        }
        try
        {
            if (!_sounds.TryGetValue(name, out var sp))
            {
                string path = Path.Combine(AppContext.BaseDirectory, "sounds", name + ".wav");
                sp = File.Exists(path) ? new SoundPlayer(path) : null;
                sp?.Load();
                _sounds[name] = sp;
            }
            sp?.PlayLooping();
        }
        catch (Exception)
        {
            // sound is optional
        }
    }

    // Enter at a stop: first press opens the doors, second press closes them
    private void BeginBoarding()
    {
        if (_lineActive && _boarding)
        {
            CloseDoors(false);
            return;
        }
        if (!_lineActive || _lineIndex >= _stops.Count)
        {
            return;
        }
        var st = _stops[_lineIndex];
        if (DistTo(st) > st.Radius || Math.Abs(_f.Speed) >= _s.MinSpeed)
        {
            _lastEvent.Text = "stop inside the bus stop first";
            return;
        }
        bool last = _lineIndex == _stops.Count - 1;
        _alightTotal = last ? _onBoard : (int)Math.Round(_onBoard * _rng.NextDouble() * 0.6);
        _alightLeft = _alightTotal;
        int want = last ? 0 : _rng.Next(_s.BoardMin, Math.Max(_s.BoardMin, _s.BoardMax) + 1);
        _boardTotal = Math.Min(want, Math.Max(0, _s.Capacity - (_onBoard - _alightTotal)));
        _boardLeft = _boardTotal;
        _boardedDone = 0;
        _boardT = 0;
        _stepsPlaying = false;
        _nextPax = 0.9 + _rng.NextDouble() * 0.8;
        _boarding = true;
        _dwell = 0;
        if (!_arrivedMarked)
        {
            _arrivedMarked = true;
            _arriveGame = _f.GameTime;
        }
        Play("door_open", null);
    }

    private void BoardingTick(double dt)
    {
        var s = _s;
        var st = _stops[_lineIndex];
        _boardT += dt;
        bool busy = _alightLeft > 0 || _boardLeft > 0;
        if (busy)
        {
            if (_boardT > 0.8 && !_stepsPlaying)
            {
                PlayLoop("steps");
                _stepsPlaying = true;
            }
            _nextPax -= dt;
            if (_nextPax <= 0)
            {
                if (_alightLeft > 0)
                {
                    _alightLeft--;
                    _onBoard = Math.Max(0, _onBoard - 1);
                }
                else
                {
                    _boardLeft--;
                    _boardedDone++;
                    _onBoard++;
                    _carried++;
                }
                _nextPax = s.PaxPaceMin + _rng.NextDouble() * Math.Max(0.1, s.PaxPaceMax - s.PaxPaceMin);
                if (_rng.NextDouble() < 0.12)
                {
                    _nextPax += 1.5 + _rng.NextDouble() * 2.0;   // someone is looking for the ticket
                }
            }
            _tripLine.Text = string.Format(Inv, "{0}: off {1}/{2}  on {3}/{4}   Enter = close",
                st.Name, _alightTotal - _alightLeft, _alightTotal, _boardedDone, _boardTotal);
        }
        else
        {
            if (_stepsPlaying)
            {
                StopSound("steps");
                _stepsPlaying = false;
            }
            _tripLine.Text = string.Format(Inv, "{0}: all aboard ({1})  press Enter to close the doors", st.Name, _onBoard);
        }
    }

    private void CloseDoors(bool forced)
    {
        if (!_lineActive || !_boarding || _lineIndex >= _stops.Count)
        {
            return;
        }
        int left = _alightLeft + _boardLeft;
        if (_stepsPlaying)
        {
            StopSound("steps");
            _stepsPlaying = false;
        }
        int pen = 0;
        if (left > 0)
        {
            pen = _rng.Next(_s.LeftBehindMin, Math.Max(_s.LeftBehindMin, _s.LeftBehindMax) + 1);
            if (_onBoard > 0)
            {
                _scoreValue = Math.Max(0.0, _scoreValue - pen);
                _calm = 0;
            }
            else
            {
                _lateTotal += pen;
            }
            _tripEvents["Doors closed early"] = _tripEvents.GetValueOrDefault("Doors closed early") + 1;
            Play("closing_bad", SystemSounds.Hand);
        }
        else
        {
            Play("closing", SystemSounds.Asterisk);
        }
        ServeCurrent();
        if (pen > 0)
        {
            _lastEvent.Text = $"{_lastEvent.Text}   -{pen} pts doors closed early ({left} left)";
        }
    }

    private void ToggleLine()
    {
        if (_lineActive)
        {
            FinishLine(false);
            return;
        }
        if (_stale)
        {
            _lastEvent.Text = "no game data - cannot start a line";
            return;
        }
        if (_stops.Count < 2)
        {
            _summary.Text = "Mark at least 2 stops first (Ctrl+Alt+M).";
            return;
        }
        if (_tripActive)
        {
            FinishTrip(false);
        }
        // the line starts at the stop nearest to the truck
        int best = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < _stops.Count; i++)
        {
            double dx = _f.PosX - _stops[i].X;
            double dz = _f.PosZ - _stops[i].Z;
            double d = Math.Sqrt(dx * dx + dz * dz);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        _lineActive = true;
        _announced = false;
        _lineStart = best;
        BuildPlan(best);
        _lineStartGame = _f.GameTime;
        _lateTotal = 0;
        _arrivedMarked = false;
        _boarding = false;
        _segLog.Clear();
        _lineIndex = best;
        _lineServed = 0;
        _lineMissed = 0;
        _onBoard = 0;
        _carried = 0;
        _dwell = 0;
        _wasInside = false;
        _lineMoveTime = 0;
        _lineScoreSum = 0;
        _tripEvents.Clear();
        _scoreValue = 100.0;   // new passengers
        _calm = 0;
        _summary.Text = "";
        _lastEvent.Text = $"line started at {_stops[best].Name}";
    }

    private static string LinesDir => Path.Combine(AppContext.BaseDirectory, "lines");

    private static List<string> LineFiles()
    {
        try
        {
            if (!Directory.Exists(LinesDir))
            {
                return new List<string>();
            }
            return Directory.GetFiles(LinesDir, "*.json")
                .Where(p => !Path.GetFileName(p).StartsWith("_"))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception)
        {
            return new List<string>();
        }
    }

    private void AutoSaveWorking()
    {
        try
        {
            if (_stops.Count > 0)
            {
                Directory.CreateDirectory(LinesDir);
                File.WriteAllText(Path.Combine(LinesDir, "_autosave.json"), JsonSerializer.Serialize(_stops, JsonOpts));
            }
        }
        catch (Exception)
        {
            // best effort
        }
    }

    private void SaveLine()
    {
        if (_stops.Count < 2)
        {
            _lastEvent.Text = "a line needs at least 2 stops";
            return;
        }
        try
        {
            Directory.CreateDirectory(LinesDir);
            string name = _lineName;
            if (name.Length == 0)
            {
                int n = 1;
                while (File.Exists(Path.Combine(LinesDir, $"Line-{n}.json")))
                {
                    n++;
                }
                name = $"Line-{n}";
            }
            File.WriteAllText(Path.Combine(LinesDir, name + ".json"), JsonSerializer.Serialize(_stops, JsonOpts));
            _lineName = name;
            RefreshLineList();
            _lastEvent.Text = $"saved line {name} ({_stops.Count} stops)";
        }
        catch (Exception)
        {
            _lastEvent.Text = "could not save the line";
        }
    }

    private void CycleLine(int dir)
    {
        if (_lineActive)
        {
            _lastEvent.Text = "finish the line first (Ctrl+Alt+L)";
            return;
        }
        var files = LineFiles();
        if (files.Count == 0)
        {
            _lastEvent.Text = "no saved lines (Ctrl+Alt+S saves the current stops)";
            return;
        }
        try
        {
            AutoSaveWorking();
            int cur = files.FindIndex(p => string.Equals(Path.GetFileNameWithoutExtension(p), _lineName, StringComparison.OrdinalIgnoreCase));
            int next = cur < 0 ? (dir > 0 ? 0 : files.Count - 1) : (cur + dir + files.Count) % files.Count;
            var loaded = JsonSerializer.Deserialize<List<BusStop>>(File.ReadAllText(files[next]));
            if (loaded == null)
            {
                return;
            }
            _stops = loaded;
            _lineName = Path.GetFileNameWithoutExtension(files[next]);
            SaveStops();
            RefreshLineList();
            _lastEvent.Text = $"line {_lineName} loaded ({_stops.Count} stops)";
        }
        catch (Exception)
        {
            _lastEvent.Text = "could not load the line";
        }
    }

    private void NewLine()
    {
        if (_lineActive)
        {
            _lastEvent.Text = "finish the line first (Ctrl+Alt+L)";
            return;
        }
        AutoSaveWorking();
        _stops.Clear();
        _lineName = "";
        SaveStops();
        RefreshLineList();
        _lastEvent.Text = "new empty line - mark stops with Ctrl+Alt+M";
    }

    private void ReverseLine()
    {
        if (_lineActive)
        {
            _lastEvent.Text = "finish the line first (Ctrl+Alt+L)";
            return;
        }
        if (_stops.Count < 2)
        {
            return;
        }
        AutoSaveWorking();
        _stops.Reverse();
        _lineName = "";
        SaveStops();
        RefreshLineList();
        _lastEvent.Text = "stops reversed - Ctrl+Alt+S saves it as a new line";
    }

    private void RefreshLineList()
    {
        var files = LineFiles();
        if (files.Count == 0)
        {
            _linesList.Text = "no saved lines   (Ctrl+Alt+S saves the stops)";
            return;
        }
        int cur = files.FindIndex(p => string.Equals(Path.GetFileNameWithoutExtension(p), _lineName, StringComparison.OrdinalIgnoreCase));
        int first = Math.Max(0, Math.Min(Math.Max(cur, 0) - 2, files.Count - 5));
        var sb = new System.Text.StringBuilder();
        for (int i = first; i < Math.Min(files.Count, first + 5); i++)
        {
            string n = Path.GetFileNameWithoutExtension(files[i]);
            sb.Append(i == cur ? ">> " : "    ").Append(n).Append(i == cur ? " <<" : "").Append('\n');
        }
        _linesList.Text = "Lines (PgUp / PgDn)\n" + sb.ToString().TrimEnd();
    }

    private void SkipStop()
    {
        if (_lineActive && _lineIndex < _stops.Count)
        {
            MissCurrent("skipped");
        }
    }

    private void MissCurrent(string why)
    {
        _lineMissed++;
        _lastEvent.Text = $"missed {_stops[_lineIndex].Name} ({why})";
        if (_s.Sounds)
        {
            Play("missed", SystemSounds.Hand);
        }
        AdvanceLine();
    }

    private void AdvanceLine()
    {
        _lineIndex++;
        _arrivedMarked = false;
        _boarding = false;
        
        _announced = false;
        _dwell = 0;
        _wasInside = false;
        if (_lineIndex >= _stops.Count)
        {
            FinishLine(true);
        }
    }

    private void ServeCurrent()
    {
        var st = _stops[_lineIndex];
        bool last = _lineIndex == _stops.Count - 1;
        int alight = _s.ManualBoarding ? (_alightTotal - _alightLeft) : (last ? _onBoard : (int)Math.Round(_onBoard * _rng.NextDouble() * 0.6));
        int board = _s.ManualBoarding ? _boardedDone : (last ? 0 : _rng.Next(_s.BoardMin, Math.Max(_s.BoardMin, _s.BoardMax) + 1));
        if (!_s.ManualBoarding)
        {
            board = Math.Min(board, Math.Max(0, _s.Capacity - (_onBoard - alight)));
        }
        if (!_s.ManualBoarding)
        {
            _onBoard = _onBoard - alight + board;
            _carried += board;
        }
        
        _lineServed++;
        string timing = "";
        if (_lineIndex > _lineStart && _lineIndex < _plan.Count)
        {
            double actual = (double)(int)(_arriveGame - _lineStartGame);
            double diff = actual - _plan[_lineIndex];
            double over = Math.Max(0.0, diff - _s.StopLateGraceMin);
            _lateTotal += Math.Min(over * _s.StopLatePenaltyPerMin, _s.StopLateCap);
            timing = diff > _s.StopLateGraceMin
                ? string.Format(Inv, "  late {0:0} min", diff)
                : (diff < -_s.StopLateGraceMin ? string.Format(Inv, "  early {0:0} min", -diff) : "  on time");
            _segLog.Add(string.Format(Inv, "{0}:{1:0}/{2:0}", st.Name, actual, _plan[_lineIndex]));
        }
        _lastEvent.Text = $"{st.Name}: -{alight} +{board}   on board {_onBoard}{timing}";
        if (_s.Sounds)
        {
            if (!_s.ManualBoarding)
            {
                Play("served", SystemSounds.Asterisk);
            }
        }
        AdvanceLine();
    }

    private void LineTick(double dt, Frame f, double absSpeed, bool moving)
    {
        var s = _s;
        if (moving && dt > 0)
        {
            if (_onBoard > 0)
            {
                _lineMoveTime += dt;
                _lineScoreSum += _scoreValue * dt;
            }
            
        }
        if (_lineIndex >= _stops.Count)
        {
            return;
        }
        var st = _stops[_lineIndex];
        double dx = f.PosX - st.X;
        double dz = f.PosZ - st.Z;
        double d = Math.Sqrt(dx * dx + dz * dz);
        bool inside = d <= st.Radius;
        if (!_announced && !inside && d <= s.ApproachMeters)
        {
            _announced = true;
            Play("approach", SystemSounds.Question);
        }

        if (inside)
        {
            if (!_wasInside && _s.Sounds && !_boarding)
            {
                Play("enter", SystemSounds.Beep);
            }
            _wasInside = true;
            if (s.ManualBoarding && _boarding)
            {
                BoardingTick(dt);
                return;
            }
            if (absSpeed < s.MinSpeed)
            {
                if (!_arrivedMarked)
                {
                    _arrivedMarked = true;
                    _arriveGame = f.GameTime;
                    if (!s.ManualBoarding)
                    {
                        _boarding = true;
                        Play("boarding", null);
                    }
                }
                if (!s.ManualBoarding || _boarding)
                {
                    _dwell += dt;
                }
                else
                {
                    _tripLine.Text = "stopped - press Enter to open the doors";
                    return;
                }
                if (_dwell >= s.DwellSeconds)
                {
                    ServeCurrent();
                    return;
                }
                _tripLine.Text = string.Format(Inv, "boarding at {0}...  {1:0} s", st.Name, Math.Max(0.0, s.DwellSeconds - _dwell));
                return;
            }
            _dwell = 0;
        }
        else if (_wasInside && d > st.Radius * 1.5)
        {
            if (_boarding)
            {
                CloseDoors(true);
            }
            else
            {
                MissCurrent("not served");
            }
            return;
        }
        _tripLine.Text = string.Format(Inv, "line {0}/{1}  next {2} {3:0} m  on board {4}",
            _lineIndex + 1, _stops.Count, st.Name, d, _onBoard) + DueText();
    }

    private void FinishLine(bool completed)
    {
        _lineActive = false;
        _scoreValue = 100.0;
        _tripLine.Text = "";
        double avg = _lineMoveTime > 1.0 ? _lineScoreSum / _lineMoveTime : _scoreValue;
        double penalty = Math.Min(_lineMissed * _s.MissPenalty, _s.MissPenaltyCap) + _lateTotal;
        double final = Math.Clamp(avg - penalty, 0.0, 100.0);
        int stars = final >= 90 ? 5 : final >= 75 ? 4 : final >= 60 ? 3 : final >= 40 ? 2 : 1;
        string starText = new string('\u2605', stars) + new string('\u2606', 5 - stars);
        string events = _tripEvents.Count == 0
            ? "no comfort problems"
            : string.Join(", ", _tripEvents.Select(kv => $"{kv.Key} x{kv.Value}"));
        int planned = _stops.Count - _lineStart;
        if (_stepsPlaying)
        {
            StopSound("steps");
            _stepsPlaying = false;
        }
        if (_segLog.Count > 0)
        {
            events += " | schedule " + string.Join(" ", _segLog);
        }
        if (_s.Sounds)
        {
            Play("finished", SystemSounds.Exclamation);
        }

        _summary.Text = string.Format(Inv,
            "{0}: score {1:0}  {2}\nstops {3}/{4} served, {5} missed (-{6:0})\ncomfort {7:0}, carried {8} passengers\n{9}",
            completed ? "Line finished" : "Line stopped", final, starText, _lineServed, planned, _lineMissed, penalty, avg, _carried, events);

        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "lines.csv");
            if (!File.Exists(path))
            {
                File.WriteAllText(path, "time,completed,stops,served,missed,carried,comfort,final,stars,events\n");
            }
            File.AppendAllText(path, string.Format(Inv,
                "{0:s},{1},{2},{3},{4},{5},{6:0},{7:0},{8},\"{9}\"\n",
                DateTime.Now, completed, planned, _lineServed, _lineMissed, _carried, avg, final, stars, events));
        }
        catch (Exception)
        {
            // history is optional
        }
    }

    private void UpdateStopsLine(Frame f, double absSpeed)
    {
        if (_stops.Count == 0)
        {
            _stopsLine.Text = "no stops (Ctrl+Alt+M marks one here)";
            return;
        }
        BusStop? best = null;
        double bestDist = double.MaxValue;
        foreach (var st in _stops)
        {
            double dx = f.PosX - st.X;
            double dz = f.PosZ - st.Z;
            double d = Math.Sqrt(dx * dx + dz * dz);
            if (d < bestDist)
            {
                bestDist = d;
                best = st;
            }
        }
        bool here = best != null && bestDist <= best.Radius && absSpeed < _s.MinSpeed;
        _stopsLine.Text = (_lineName.Length > 0 ? "[" + _lineName + "] " : "") + string.Format(Inv, "stops {0}   nearest {1}  {2:0} m{3}",
            _stops.Count, best?.Name, bestDist, here ? "  (here)" : "");
    }

    private void Step(double dt, Frame f)
    {
        var s = _s;
        _f = f;
        if (_calHave)
        {
            double cdx = f.PosX - _calLastX;
            double cdz = f.PosZ - _calLastZ;
            double cstep = Math.Sqrt(cdx * cdx + cdz * cdz);
            if (cstep < 100.0 && dt > 0)
            {
                _calPos += cstep;
                _calSpeed += Math.Abs(f.Speed) * dt;
            }
        }
        _calLastX = f.PosX;
        _calLastZ = f.PosZ;
        _calHave = true;
        string ratio = _calSpeed > 200.0 ? string.Format(Inv, "  scale {0:0.00}", _calPos / _calSpeed) : "";
        Text = string.Format(Inv, "SafarBus  x{0:0} z{1:0}{2}", f.PosX, f.PosZ, ratio);

        // a new GPS route (from nothing or from a finished one) starts a trip
        if (!_tripActive && !_lineActive && s.AutoTrip && _prevNav < s.ArriveMeters * 2.0 && f.NavDistance >= s.MinTripMeters)
        {
            StartTrip();
        }

        // vehicle space: forward is negative z, so forward acceleration = -z
        Push(_alongWin, -f.LinZ, s.SmoothN);
        double latRaw = Math.Abs(f.LinX);
        if (s.UseYawRate)
        {
            // angular velocity is in rotations per second: side acceleration = speed * omega
            latRaw = Math.Max(latRaw, Math.Abs(f.Speed) * Math.Abs(f.AngVelY) * 2.0 * Math.PI);
        }
        Push(_latWin, latRaw, s.LatSmoothN);
        double along = _alongWin.Average();
        double lat = _latWin.Average();

        double absSpeed = Math.Abs(f.Speed);
        double speedKmh = absSpeed * 3.6;
        double limitKmh = f.NavLimit * 3.6;
        bool moving = absSpeed > s.MinSpeed;

        if (moving && dt > 0)
        {
            bool launching = absSpeed < s.LaunchSpeed;
            double speedE = limitKmh > 5.0
                ? (speedKmh - limitKmh - s.SpeedTolKmh) / Math.Max(s.SpeedFullKmh, 1.0)
                : -1.0;

            double loss = 0;
            double sdt = ScoringActive() ? dt : 0.0;
            loss += Apply("Hard braking", (s.BrakeNeedsPedal && f.Brake < s.PedalMin) ? -1.0 : Level(-along, s.BrakeOk, s.BrakeFull), s.BrakeRate, s.BrakeCap, sdt);
            loss += Apply("Hard acceleration", (launching || (s.AccelNeedsPedal && f.Throttle < s.PedalMin)) ? -1.0 : Level(along, s.AccelOk, s.AccelFull), s.AccelRate, s.AccelCap, sdt);
            loss += Apply("Sharp turn", Level(lat, s.LatOk, s.LatFull), s.LatRate, s.LatCap, sdt);
            loss += Apply("Speeding", speedE, s.SpeedRate, s.SpeedCap, sdt);

            if (loss > 0)
            {
                _scoreValue -= loss;
                _calm = 0;
            }
            else
            {
                _calm += dt;
                if (_calm > s.CalmGrace)
                {
                    _scoreValue += s.RecoverRate * dt;
                }
            }
            _scoreValue = Math.Clamp(_scoreValue, 0.0, 100.0);
            if (sdt <= 0.0)
            {
                _scoreValue = 100.0;
                _calm = 0;
            }
        }

        int shown = (int)Math.Round(_scoreValue);
        _score.Text = shown.ToString();
        _score.ForeColor = shown >= 80 ? Color.LimeGreen : shown >= 50 ? Color.Orange : Color.Tomato;
        SetStatus((moving ? "Driving" : "Stopped") + (_lineActive ? "   [LINE]" : ""), Color.Gainsboro);
        _detail.Text = $"{speedKmh:0} km/h    accel {along:+0.0;-0.0;0.0}    side {lat:0.0}  (yaw {Math.Abs(f.Speed) * Math.Abs(f.AngVelY) * 2.0 * Math.PI:0.0})";
        _nav.Text = f.NavDistance > 0
            ? $"limit {limitKmh:0}    route {f.NavDistance / 1000.0:0.0} km    ETA {f.NavTime / 60.0:0} min"
            : $"limit {limitKmh:0}    no route";

        if (_tripActive)
        {
            TripTick(dt, f, absSpeed, moving);
        }
        else
        {
            _tripLine.Text = s.AutoTrip ? "no trip (set a GPS route)" : "no trip";
        }
        if (_lineActive)
        {
            LineTick(dt, f, absSpeed, moving);
        }
        UpdateStopsLine(f, absSpeed);
        _prevNav = f.NavDistance;
    }

    private void CloseMap()
    {
        _view?.Dispose();
        _view = null;
        _mmf?.Dispose();
        _mmf = null;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _timer.Stop();
        CloseMap();
        base.OnFormClosed(e);
    }
}
