using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SoundPal.Core;
using Microsoft.Win32;

namespace SoundPal.App;

public partial class MainWindow : Window
{
    private readonly AudioEngine _engine = new();
    private readonly DispatcherTimer _uiTimer;
    private DispatcherTimer? _saveTimer;
    private readonly DispatcherTimer _recordTimer;
    private readonly AppSettings _settings;
    private readonly ObservableCollection<Track> _playlist = new();
    private readonly List<PlaylistCategory> _categories = new();
    private WavRecorder? _recorder;
    private System.Windows.Forms.NotifyIcon? _tray;
    private int _activeCategory;
    private bool _reallyExit;
    private bool _loading = true;
    private bool _refreshingProcesses;
    private bool _switching;
    private bool _userSeeking;
    private Track? _playingTrack;
    private int _deviceTicks;
    private string _deviceSignature = string.Empty;
    private string _lastEngineError = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        AppSettings.MigrateLegacy();
        var firstRun = !AppSettings.Exists;
        _settings = AppSettings.Load();

        LstPlaylist.ItemsSource = _playlist;
        CmbMode.ItemsSource = new[] { "顺序播放", "列表循环", "单曲循环", "随机播放" };
        CmbMode.SelectedIndex = 0;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _uiTimer.Tick += (_, _) => OnTick();

        // 改动后立刻落盘（防抖 0.7 秒），避免被强杀时丢曲库
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            PersistSettings();
        };
        _uiTimer.Start();

        _recordTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _recordTimer.Tick += (_, _) => StopRecording();

        LoadDevices();
        _deviceSignature = DeviceSignature();
        CmbProcess.SelectionChanged += CmbProcess_SelectionChanged;
        ApplySettings();
        RefreshProcesses(_settings.ProcessName);
        _loading = false;

        // 每次启动都把开机自启项重新指向当前 exe，升级或换目录后不会指向旧路径
        if (ChkAutostart.IsChecked == true) SetAutostart(true);

        SetupTray();
        RemoveLegacyAutostart();
        Closing += OnClosing;

        var startHidden = Environment.GetCommandLineArgs().Contains("--tray", StringComparer.OrdinalIgnoreCase);
        if (startHidden)
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }

        Loaded += (_, _) =>
        {
            if (startHidden) Hide();

            // 没有虚拟声卡就没有意义，先引导用户装 VB-CABLE（托盘启动时不打扰）
            var forceCablePrompt = Environment.GetEnvironmentVariable("SOUNDPAL_FORCE_CABLE_PROMPT") == "1";
            if ((forceCablePrompt || !AudioDevices.HasVirtualCable()) && !startHidden)
            {
                var prompt = new CableWindow { Owner = this };
                prompt.ShowDialog();
                RefreshDevices();
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_engine.IsRunning) return;
                if (!TryStartEngine(interactive: false))
                {
                    TxStatus.Text = "待机直通未启动：" + _lastEngineError;
                    return;
                }
                ApplySources();
            }), DispatcherPriority.ApplicationIdle);
        };

        // 首次运行默认开启自启；但依赖框架的构建（bin\Debug）不默认开启——
        // 那种 exe 启动时要找系统里的 .NET 运行时，开机时找不到就会弹安装提示
        if (firstRun && IsSelfContainedBuild) ChkAutostart.IsChecked = true;
    }

    /// <summary>单文件自包含发布时 entry assembly 没有路径；依赖框架的构建会有 .dll 路径。</summary>
    private static bool IsSelfContainedBuild =>
        string.IsNullOrEmpty(System.Reflection.Assembly.GetEntryAssembly()?.Location);

    // ------------------------------------------------------------- devices

    private void LoadDevices()
    {
        var mics = AudioDevices.Capture();
        CmbMic.ItemsSource = mics;
        CmbRec.ItemsSource = mics.ToList();

        var outputs = AudioDevices.Render();
        CmbOut.ItemsSource = outputs;

        var monitors = new List<MonitorChoice> { new("（关闭）", null) };
        foreach (var device in outputs.Where(d => !d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)))
            monitors.Add(new MonitorChoice(device.Name, device));
        CmbMonitor.ItemsSource = monitors;
        CmbMonitor.SelectedIndex = 0;

        CmbMic.SelectionChanged += Device_Changed;
        CmbOut.SelectionChanged += Device_Changed;
        CmbMonitor.SelectionChanged += Device_Changed;
    }

    private static void SelectById(ComboBox combo, string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        foreach (var item in combo.Items)
        {
            if (item is AudioDevice device && device.Id == id) { combo.SelectedItem = item; return; }
            if (item is MonitorChoice choice && choice.Device?.Id == id) { combo.SelectedItem = item; return; }
        }
    }

    private void ApplySettings()
    {
        var s = _settings;

        SelectById(CmbMic, s.MicDeviceId);
        SelectById(CmbOut, s.OutDeviceId);
        SelectById(CmbRec, s.RecDeviceId);
        SelectById(CmbMonitor, s.MonitorDeviceId);
        ChkMonitor.IsChecked = s.MonitorMixEnabled;
        SldMon.Value = s.MonitorMixGain;
        ChkSourceMonitor.IsChecked = s.MonitorSourceEnabled;
        SldSourceMon.Value = s.MonitorSourceGain;

        if (CmbMic.SelectedItem is null && CmbMic.Items.Count > 0)
        {
            var mics = CmbMic.Items.Cast<AudioDevice>().ToList();
            CmbMic.SelectedItem =
                mics.FirstOrDefault(d => d.Name.Contains("Headset Microphone", StringComparison.OrdinalIgnoreCase))
                ?? mics.FirstOrDefault(d => !d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
                ?? mics[0];
        }

        if (CmbOut.SelectedItem is null && CmbOut.Items.Count > 0)
        {
            var outputs = CmbOut.Items.Cast<AudioDevice>().ToList();
            CmbOut.SelectedItem =
                outputs.FirstOrDefault(d => d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
                ?? outputs.FirstOrDefault(d => d.IsDefault)
                ?? outputs[0];
        }

        if (CmbRec.SelectedItem is null && CmbRec.Items.Count > 0)
        {
            var mics = CmbRec.Items.Cast<AudioDevice>().ToList();
            CmbRec.SelectedItem = mics.FirstOrDefault(d => d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)) ?? mics[0];
        }

        SldA.Value = s.GainA;
        SldB.Value = s.GainB;
        SldDepth.Value = s.DuckDepth;
        SldMon.Value = s.MonitorMixGain;
        ChkDuck.IsChecked = s.DuckEnabled;

        ChkAMuffle.IsChecked = s.AMuffle;
        ChkARadio.IsChecked = s.ARadio;
        ChkAWind.IsChecked = s.AWind;
        ChkMMuffle.IsChecked = s.MMuffle;
        ChkMRadio.IsChecked = s.MRadio;
        ChkMWind.IsChecked = s.MWind;

        SldACutoff.Value = s.ACutoff;
        SldADrive.Value = s.ARadioDrive;
        SldAWind.Value = s.AWindAmount;
        SldBCutoff.Value = s.BCutoff;
        SldBDrive.Value = s.BRadioDrive;
        SldBWind.Value = s.BWindAmount;

        ChkMinimize.IsChecked = s.MinimizeToTray;
        ChkAutostart.IsChecked = IsAutostartEnabled();

        _categories.Clear();
        _categories.AddRange(s.Categories.Count > 0 ? s.Categories : new List<PlaylistCategory> { new() });
        LoadCategory(s.ActiveCategory);

        ApplyEffects();
    }

    private void LoadCategory(int index)
    {
        _switching = true;
        try
        {
            _activeCategory = Math.Clamp(index, 0, Math.Max(0, _categories.Count - 1));
            var category = CurrentCategory;

            _playlist.Clear();
            if (category is not null)
                foreach (var path in category.Tracks.Where(File.Exists)) _playlist.Add(new Track(path));
            Renumber();
            if (_playlist.Count > 0) LstPlaylist.SelectedIndex = 0;

            RefreshCategoryList();
            CmbMode.SelectedIndex = ModeIndex(category?.Mode);
            UpdateTitle();
        }
        finally
        {
            _switching = false;
        }

        LoadDurations();
    }

    private void RefreshCategoryList()
    {
        SaveCurrentCategory();
        var items = _categories
            .Select((c, i) => new CategoryItem(c.Name, i == _activeCategory ? _playlist.Count : c.Tracks.Count, i))
            .ToList();
        LstCategories.ItemsSource = items;
        LstCategories.SelectedIndex = _activeCategory;
    }

    private PlaylistCategory? CurrentCategory =>
        _activeCategory >= 0 && _activeCategory < _categories.Count ? _categories[_activeCategory] : null;

    private void SaveCurrentCategory()
    {
        var category = CurrentCategory;
        if (category is null) return;
        category.Tracks = _playlist.Select(t => t.Path).ToList();
        SaveSoon();
    }

    /// <summary>改动后延时落盘，避免被强杀时丢掉曲库和设置。</summary>
    private void SaveSoon()
    {
        if (_loading || _saveTimer is null) return;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void PersistSettings()
    {
        try
        {
            CaptureSettings().Save();
        }
        catch (Exception ex)
        {
            Log("settings save failed: " + ex.Message);
        }
    }

    private void Renumber()
    {
        for (var i = 0; i < _playlist.Count; i++) _playlist[i].Index = i + 1;
    }

    private void LoadDurations()
    {
        var tracks = _playlist.ToList();
        foreach (var track in tracks) track.DurationText = "…";
        if (tracks.Count == 0) return;

        Task.Run(() =>
        {
            foreach (var track in tracks)
            {
                var duration = AudioFileInfo.Duration(track.Path);
                var text = duration > TimeSpan.Zero ? FormatTime(duration) : "--:--";
                Dispatcher.BeginInvoke(new Action(() => track.DurationText = text));
            }
        });
    }

    private static int ModeIndex(string? mode) => mode switch
    {
        "repeatAll" => 1,
        "repeatOne" => 2,
        "shuffle" => 3,
        _ => 0
    };

    private static string ModeName(int index) => index switch
    {
        1 => "repeatAll",
        2 => "repeatOne",
        3 => "shuffle",
        _ => "sequential"
    };

    private AppSettings CaptureSettings()
    {
        var s = _settings;
        s.MicDeviceId = (CmbMic.SelectedItem as AudioDevice)?.Id;
        s.OutDeviceId = (CmbOut.SelectedItem as AudioDevice)?.Id;
        s.RecDeviceId = (CmbRec.SelectedItem as AudioDevice)?.Id;
        s.MonitorDeviceId = (CmbMonitor.SelectedItem as MonitorChoice)?.Device?.Id;
        s.MonitorMixEnabled = ChkMonitor.IsChecked == true;
        s.MonitorMixGain = SldMon.Value;
        s.MonitorSourceEnabled = ChkSourceMonitor.IsChecked == true;
        s.MonitorSourceGain = SldSourceMon.Value;

        SaveCurrentCategory();
        s.ProcessName = (CmbProcess.SelectedItem as ProcessItem)?.Name;
        s.Categories = _categories;
        s.ActiveCategory = _activeCategory;

        s.GainA = SldA.Value;
        s.GainB = SldB.Value;
        s.DuckDepth = SldDepth.Value;
        s.DuckEnabled = ChkDuck.IsChecked == true;

        s.AMuffle = ChkAMuffle.IsChecked == true;
        s.ARadio = ChkARadio.IsChecked == true;
        s.AWind = ChkAWind.IsChecked == true;
        s.MMuffle = ChkMMuffle.IsChecked == true;
        s.MRadio = ChkMRadio.IsChecked == true;
        s.MWind = ChkMWind.IsChecked == true;

        s.ACutoff = SldACutoff.Value;
        s.ARadioDrive = SldADrive.Value;
        s.AWindAmount = SldAWind.Value;
        s.BCutoff = SldBCutoff.Value;
        s.BRadioDrive = SldBDrive.Value;
        s.BWindAmount = SldBWind.Value;

        s.MinimizeToTray = ChkMinimize.IsChecked == true;
        s.StartWithWindows = ChkAutostart.IsChecked == true;
        return s;
    }

    private void Device_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || !_engine.IsRunning) return;
        SaveSoon();
        RestartEngine();
    }

    private void RestartEngine()
    {
        var hadSource = _engine.HasSource;
        _engine.Stop();
        if (!TryStartEngine()) return;
        if (hadSource) ApplySources();
    }

    // ------------------------------------------------------------- processes

    private void RefreshProcesses_Click(object sender, RoutedEventArgs e)
        => RefreshProcesses((CmbProcess.SelectedItem as ProcessItem)?.Name);

    private void RefreshProcesses(string? selectName)
    {
        _refreshingProcesses = true;
        try
        {
            var items = new List<ProcessItem>();
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero) continue;
                    if (string.IsNullOrWhiteSpace(process.MainWindowTitle)) continue;
                    items.Add(new ProcessItem(process.Id, process.ProcessName, $"{process.ProcessName} — {process.MainWindowTitle}"));
                }
                catch
                {
                    // process vanished
                }
                finally
                {
                    process.Dispose();
                }
            }

            items.Sort((a, b) => string.Compare(a.Display, b.Display, StringComparison.CurrentCultureIgnoreCase));
            items.Insert(0, new ProcessItem(0, string.Empty, "（不抓取软件）"));

            CmbProcess.ItemsSource = items;
            var selected = !string.IsNullOrEmpty(selectName)
                ? items.FirstOrDefault(i => i.Id > 0 && string.Equals(i.Name, selectName, StringComparison.OrdinalIgnoreCase))
                : null;
            CmbProcess.SelectedItem = selected ?? items[0];
        }
        finally
        {
            _refreshingProcesses = false;
        }
    }

    private void CmbProcess_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _refreshingProcesses) return;
        ApplySources();
    }

    // ------------------------------------------------------------- playlist

    private void AddTracks_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "音频文件|*.mp3;*.wav;*.flac;*.ogg;*.m4a;*.aac;*.wma|所有文件|*.*",
            Title = "添加音频到列表",
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true) return;
        AddFilesToPlaylist(dialog.FileNames);
    }

    // ------------------------------------------------------------- 拖拽

    private const string TrackFormat = "SoundPal.Track";

    private static readonly string[] AudioExtensions =
        { ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac", ".wma" };

    private Point _dragOrigin;
    private Track? _pendingDrag;

    private static bool IsAudioFile(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private void AddFilesToPlaylist(IEnumerable<string> files, int insertAt = -1)
    {
        var added = files
            .Where(File.Exists)
            .Where(IsAudioFile)
            .Where(f => _playlist.All(t => !string.Equals(t.Path, f, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (added.Count == 0) return;

        var index = insertAt < 0 || insertAt > _playlist.Count ? _playlist.Count : insertAt;
        foreach (var file in added)
        {
            _playlist.Insert(Math.Min(index, _playlist.Count), new Track(file));
            index++;
        }

        Renumber();
        if (LstPlaylist.SelectedIndex < 0) LstPlaylist.SelectedIndex = 0;
        RefreshCategoryList();
        LoadDurations();
        UpdateTitle();
        SaveCurrentCategory();
    }

    /// <summary>从鼠标位置找到列表项绑定的数据。</summary>
    private static object? ItemUnder(DependencyObject? source, ItemsControl list)
    {
        while (source is not null && source is not ListViewItem && source is not ListBoxItem)
        {
            if (source is ContentElement content)
            {
                source = ContentOperations.GetParent(content) ?? (content as FrameworkContentElement)?.Parent;
                continue;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return source switch
        {
            ListViewItem viewItem => viewItem.DataContext,
            ListBoxItem boxItem => boxItem.DataContext,
            _ => null
        };
    }

    private void LstPlaylist_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _dragOrigin = e.GetPosition(null);
        _pendingDrag = ItemUnder(e.OriginalSource as DependencyObject, LstPlaylist) as Track;
    }

    private void LstPlaylist_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_pendingDrag is null || e.LeftButton != System.Windows.Input.MouseButtonState.Pressed) return;

        var position = e.GetPosition(null);
        if (Math.Abs(position.X - _dragOrigin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _dragOrigin.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var track = _pendingDrag;
        _pendingDrag = null;
        DragDrop.DoDragDrop(LstPlaylist, new DataObject(TrackFormat, track), DragDropEffects.Move);
    }

    private void Playlist_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasDroppableData(e) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private static bool HasDroppableData(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(TrackFormat);

    private void Playlist_Drop(object sender, DragEventArgs e)
    {
        var index = DropIndex(e);

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            AddFilesToPlaylist(files, index);
            e.Handled = true;
            return;
        }

        if (e.Data.GetData(TrackFormat) is Track track)
        {
            MoveWithinPlaylist(track, index);
            e.Handled = true;
        }
    }

    /// <summary>落点在列表项的上半部分就插到它前面，下半部分插到它后面。</summary>
    private int DropIndex(DragEventArgs e)
    {
        var target = ItemUnder(e.OriginalSource as DependencyObject, LstPlaylist) as Track;
        if (target is null) return _playlist.Count;

        var index = _playlist.IndexOf(target);
        if (index < 0) return _playlist.Count;

        if (LstPlaylist.ItemContainerGenerator.ContainerFromItem(target) is ListViewItem item)
        {
            var position = e.GetPosition(item);
            if (position.Y > item.ActualHeight / 2) index++;
        }

        return index;
    }

    private void MoveWithinPlaylist(Track track, int index)
    {
        var from = _playlist.IndexOf(track);
        if (from < 0) return;

        if (index > from) index--;
        index = Math.Clamp(index, 0, _playlist.Count - 1);
        if (index == from) return;

        _playlist.RemoveAt(from);
        _playlist.Insert(index, track);
        Renumber();
        LstPlaylist.SelectedItem = track;
        SaveCurrentCategory();
    }

    private void Categories_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasDroppableData(e) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void Categories_Drop(object sender, DragEventArgs e)
    {
        if (ItemUnder(e.OriginalSource as DependencyObject, LstCategories) is not CategoryItem target) return;

        // 外部文件：直接导入到这个分类
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            var added = files.Where(File.Exists).Where(IsAudioFile).ToList();
            if (added.Count == 0) return;

            if (target.Index == _activeCategory)
            {
                AddFilesToPlaylist(added);
            }
            else
            {
                RefreshCategoryList();
                _categories[target.Index].Tracks = _categories[target.Index].Tracks
                    .Concat(added)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                RefreshCategoryList();
            }

            e.Handled = true;
            return;
        }

        // 曲目：移动到另一个分类
        if (e.Data.GetData(TrackFormat) is Track track)
        {
            if (target.Index == _activeCategory) return;

            var from = _playlist.IndexOf(track);
            if (from < 0) return;

            _playlist.RemoveAt(from);
            Renumber();
            RefreshCategoryList();

            var destination = _categories[target.Index];
            destination.Tracks = destination.Tracks
                .Concat(new[] { track.Path })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            RefreshCategoryList();
            UpdateTitle();
            e.Handled = true;
        }
    }

    private void RemoveTrack_Click(object sender, RoutedEventArgs e)
    {
        var index = LstPlaylist.SelectedIndex;
        if (index < 0) return;
        if (ReferenceEquals(_playingTrack, _playlist[index])) _playingTrack = null;
        _playlist.RemoveAt(index);
        Renumber();
        if (_playlist.Count > 0) LstPlaylist.SelectedIndex = Math.Min(index, _playlist.Count - 1);
        RefreshCategoryList();
        UpdateTitle();
        ApplySources();
    }

    private void MoveUp_Click(object sender, RoutedEventArgs e)
    {
        var index = LstPlaylist.SelectedIndex;
        if (index <= 0) return;
        (_playlist[index - 1], _playlist[index]) = (_playlist[index], _playlist[index - 1]);
        Renumber();
        LstPlaylist.SelectedIndex = index - 1;
        SaveCurrentCategory();
    }

    private void MoveDown_Click(object sender, RoutedEventArgs e)
    {
        var index = LstPlaylist.SelectedIndex;
        if (index < 0 || index >= _playlist.Count - 1) return;
        (_playlist[index + 1], _playlist[index]) = (_playlist[index], _playlist[index + 1]);
        Renumber();
        LstPlaylist.SelectedIndex = index + 1;
        SaveCurrentCategory();
    }

    private void LstPlaylist_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switching) return;
        UpdateTitle();
    }

    private void LstPlaylist_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (LstPlaylist.SelectedItem is not Track track) return;
        PlayTrack(track);
    }

    // ------------------------------------------------------------- transport


    private void PlayTrack(Track track)
    {
        _playingTrack = track;
        if (!_engine.IsRunning && !TryStartEngine()) return;
        ApplySources();
        UpdatePlayButton();
    }

    private void StopTrack_Click(object sender, RoutedEventArgs e)
    {
        _playingTrack = null;
        ApplySources();
        UpdatePlayButton();
    }

    /// <summary>一个键管三件事：没在放就放选中曲目，在放就暂停，暂停中就继续。</summary>
    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_playingTrack is not null && _engine.HasSource)
        {
            var paused = !_engine.IsFilePaused;
            _engine.SetFilePaused(paused);
            UpdatePlayButton();

            TxStatus.Text = paused
                ? $"已暂停：{_playingTrack.Name}（麦克风照常直通）"
                : $"播放中：{_playingTrack.Name} + 麦克风 → C";
            return;
        }

        if (LstPlaylist.SelectedItem is Track track) PlayTrack(track);
    }

    private void UpdatePlayButton()
    {
        var playing = _playingTrack is not null && _engine.HasSource && !_engine.IsFilePaused;
        if (BtnPlayPause is not null) BtnPlayPause.Content = playing ? "⏸" : "▶";
    }

    private void Monitor_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _engine.SetMonitorMix(ChkMonitor.IsChecked == true, (float)SldMon.Value);
        SaveSoon();
    }

    private void SourceMonitor_Toggled(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _engine.SetMonitorSource(ChkSourceMonitor.IsChecked == true, (float)SldSourceMon.Value);
        SaveSoon();
    }

    private void SourceMonitorVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxSourceMon is null) return;
        TxSourceMon.Text = SldSourceMon.Value.ToString("0.00");
        _engine.MonitorSourceGain = (float)SldSourceMon.Value;
        SaveSoon();
    }

    private void NextTrack_Click(object sender, RoutedEventArgs e) => MoveSelection(1, wrap: true);

    private void PrevTrack_Click(object sender, RoutedEventArgs e) => MoveSelection(-1, wrap: true);

    private void MoveSelection(int delta, bool wrap)
    {
        if (_playlist.Count == 0) return;
        var index = LstPlaylist.SelectedIndex + delta;
        if (wrap)
        {
            if (index < 0) index = _playlist.Count - 1;
            if (index >= _playlist.Count) index = 0;
        }
        if (index < 0 || index >= _playlist.Count) return;

        LstPlaylist.SelectedIndex = index;

        PlayTrack(_playlist[index]);
    }

    // ------------------------------------------------------------- categories

    private void Category_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _switching) return;
        var index = LstCategories.SelectedIndex;
        if (index < 0 || index == _activeCategory) return;

        SaveCurrentCategory();
        _playingTrack = null;

        LoadCategory(index);
        ApplySources();
    }

    private void NewCategory_Click(object sender, RoutedEventArgs e)
    {
        var prompt = new PromptWindow("新建分类", "分类名称", $"分类 {_categories.Count + 1}") { Owner = this };
        if (prompt.ShowDialog() != true || string.IsNullOrWhiteSpace(prompt.Value)) return;

        SaveCurrentCategory();
        _categories.Add(new PlaylistCategory { Name = prompt.Value });
        LoadCategory(_categories.Count - 1);
    }

    private void RenameCategory_Click(object sender, RoutedEventArgs e)
    {
        var category = CurrentCategory;
        if (category is null) return;

        var prompt = new PromptWindow("重命名分类", "分类名称", category.Name) { Owner = this };
        if (prompt.ShowDialog() != true || string.IsNullOrWhiteSpace(prompt.Value)) return;

        category.Name = prompt.Value;
        RefreshCategoryList();
        UpdateTitle();
    }

    private void DeleteCategory_Click(object sender, RoutedEventArgs e)
    {
        if (_categories.Count <= 1)
        {
            MessageBox.Show(this, "至少要保留一个分类。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var category = CurrentCategory;
        var result = MessageBox.Show(this, $"删除分类「{category?.Name}」及其中的 {_playlist.Count} 个曲目？",
            "确认删除", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;

        _categories.RemoveAt(_activeCategory);
        LoadCategory(Math.Min(_activeCategory, _categories.Count - 1));
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _switching) return;
        var category = CurrentCategory;
        if (category is null) return;
        category.Mode = ModeName(CmbMode.SelectedIndex);
        SaveSoon();
    }

    private void UpdateTitle()
    {
        var category = CurrentCategory;
        var track = LstPlaylist.SelectedItem as Track;
        Title = track is null
            ? $"SoundPal — {category?.Name}"
            : $"SoundPal — {category?.Name} / {track.Name}";
    }

    // ------------------------------------------------------------- engine

    private bool TryStartEngine(bool interactive = true)
    {
        try
        {
            var mic = CmbMic.SelectedItem as AudioDevice ?? throw new InvalidOperationException("请选择麦克风设备。");
            var output = CmbOut.SelectedItem as AudioDevice ?? throw new InvalidOperationException("请选择输出设备（虚拟声卡）。");

            if (mic.Name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "麦克风 B 不能选 CABLE Output——那是本软件的输出口，会立刻形成回授啸叫。\n请选择你的真实麦克风。");

            _engine.Start(new EngineOptions
            {
                MicDeviceId = mic.Id,
                RenderDeviceId = output.Id,
                MonitorDeviceId = (CmbMonitor.SelectedItem as MonitorChoice)?.Device?.Id,
                MonitorMixEnabled = ChkMonitor.IsChecked == true,
                MonitorMixGain = (float)SldMon.Value,
                MonitorSourceEnabled = ChkSourceMonitor.IsChecked == true,
                MonitorSourceGain = (float)SldSourceMon.Value,
                SourceGain = (float)SldA.Value,
                MicGain = (float)SldB.Value,
                SourceEffects = BuildEffects(true),
                MicEffects = BuildEffects(false),
                DuckingEnabled = ChkDuck.IsChecked == true,
                DuckDepthDb = (float)SldDepth.Value
            });

            TxStatus.Text = "待机直通中（只有麦克风）";
            Log($"engine started: mic={mic.Name} out={output.Name}");
            return true;
        }
        catch (Exception ex)
        {
            _lastEngineError = ex.Message;
            Log("engine start FAILED: " + ex);
            TxStatus.Text = "启动失败：" + ex.Message;
            if (interactive)
                MessageBox.Show(this, ex.Message, "启动失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private async void ApplySources()
    {
        if (_loading) return;

        if (!_engine.IsRunning && !TryStartEngine(interactive: false)) return;

        try
        {
            var process = CmbProcess.SelectedItem as ProcessItem;
            int? pid = process is { Id: > 0 } ? process.Id : null;
            var file = _playingTrack is not null && File.Exists(_playingTrack.Path) ? _playingTrack.Path : null;

            if (pid is null && file is null)
            {
                if (_engine.HasSource) await Task.Run(() => _engine.ClearSource());
            }
            else
            {
                await Task.Run(() => _engine.SetSource(pid, file));
                UpdatePlayButton();
            }

            UpdateStatus(pid, file);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "切换音源失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateStatus(int? pid, string? file)
    {
        var capturing = pid is not null ? (CmbProcess.SelectedItem as ProcessItem)?.Name : null;
        var playing = _playingTrack is not null ? _playingTrack.Name : null;

        TxStatus.Text = (capturing, playing) switch
        {
            (null, null) => "待机直通中（只有麦克风）",
            (not null, null) => $"抓取中：{capturing} + 麦克风 → C",
            (null, not null) => $"播放中：{playing} + 麦克风 → C",
            _ => $"混音中：{capturing} + {playing} + 麦克风 → C"
        };
    }

    private void StopAll_Click(object sender, RoutedEventArgs e)
    {
        _playingTrack = null;
        SelectNoProcess();
        if (_engine.HasSource) _engine.ClearSource();
        UpdateStatus(null, null);
    }

    private void SelectNoProcess()
    {
        if (CmbProcess.Items.Count > 0) CmbProcess.SelectedIndex = 0;
    }

    // ------------------------------------------------------------- tick

    private void OnTick()
    {
        UpdateLevels();
        UpdateProgress();
        AdvancePlaylistIfNeeded();
        CheckDevices();
    }

    // ------------------------------------------------------------- seek

    private void SldProgress_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_engine.HasSource || _playingTrack is null) return;
        _userSeeking = true;
        SeekToPointer(e);
    }

    private void SldProgress_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_userSeeking) SeekToPointer(e);
    }

    private void SldProgress_MouseUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_userSeeking) return;
        SeekToPointer(e);
        _userSeeking = false;
    }

    private void SeekToPointer(System.Windows.Input.MouseEventArgs e)
    {
        var width = Math.Max(1, SldProgress.ActualWidth);
        var x = Math.Clamp(e.GetPosition(SldProgress).X, 0, width);
        var value = x / width * SldProgress.Maximum;
        SldProgress.Value = value;
        _engine.Seek(TimeSpan.FromSeconds(value));
    }

    // ------------------------------------------------------------- hot plug

    private static string DeviceSignature()
    {
        var render = string.Join(",", AudioDevices.Render().Select(d => d.Id));
        var capture = string.Join(",", AudioDevices.Capture().Select(d => d.Id));
        return render + "|" + capture;
    }

    private void CheckDevices()
    {
        if (++_deviceTicks < 30) return; // every ~3 s
        _deviceTicks = 0;

        string signature;
        try { signature = DeviceSignature(); }
        catch { return; }

        if (signature == _deviceSignature) return;
        _deviceSignature = signature;
        RefreshDevices();
    }

    private void RefreshDevices()
    {
        var micId = (CmbMic.SelectedItem as AudioDevice)?.Id;
        var outId = (CmbOut.SelectedItem as AudioDevice)?.Id;
        var recId = (CmbRec.SelectedItem as AudioDevice)?.Id;
        var monId = (CmbMonitor.SelectedItem as MonitorChoice)?.Device?.Id;

        var wasLoading = _loading;
        _loading = true;
        try
        {
            var mics = AudioDevices.Capture();
            CmbMic.ItemsSource = mics;
            CmbRec.ItemsSource = mics.ToList();

            var outputs = AudioDevices.Render();
            CmbOut.ItemsSource = outputs;

            var monitors = new List<MonitorChoice> { new("（关闭）", null) };
            foreach (var device in outputs.Where(d => !d.Name.Contains("CABLE", StringComparison.OrdinalIgnoreCase)))
                monitors.Add(new MonitorChoice(device.Name, device));
            CmbMonitor.ItemsSource = monitors;

            SelectById(CmbMic, micId);
            SelectById(CmbOut, outId);
            SelectById(CmbRec, recId);
            SelectById(CmbMonitor, monId);

            if (CmbMic.SelectedIndex < 0 && CmbMic.Items.Count > 0) CmbMic.SelectedIndex = 0;
            if (CmbOut.SelectedIndex < 0 && CmbOut.Items.Count > 0) CmbOut.SelectedIndex = 0;
            if (CmbRec.SelectedIndex < 0 && CmbRec.Items.Count > 0) CmbRec.SelectedIndex = 0;
            if (CmbMonitor.SelectedIndex < 0) CmbMonitor.SelectedIndex = 0;
        }
        finally
        {
            _loading = wasLoading;
        }

        if (!_engine.IsRunning) return;

        if (CmbMic.SelectedItem is null || CmbOut.SelectedItem is null)
        {
            _engine.Stop();
            TxStatus.Text = "音频设备已断开，插回后会自动恢复";
            return;
        }

        Log("devices changed, restarting engine");
        RestartEngine();
    }

    private void UpdateProgress()
    {
        if (SldProgress is null) return;
        if (_userSeeking) return;
        if (!_engine.HasSource || _playingTrack is null)
        {
            SldProgress.Value = 0;
            TxTime.Text = "00:00 / 00:00";
            return;
        }

        var duration = _engine.FileDuration;
        var position = _engine.FilePosition;
        SldProgress.Maximum = Math.Max(1, duration.TotalSeconds);
        if (position <= duration) SldProgress.Value = position.TotalSeconds;
        TxTime.Text = $"{FormatTime(position)} / {FormatTime(duration)}";
    }

    private static string FormatTime(TimeSpan time)
        => $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";

    private void AdvancePlaylistIfNeeded()
    {
        if (!_engine.IsRunning || !_engine.FileEnded) return;
        if (_playingTrack is null || _playlist.Count == 0) return;

        _engine.ClearFileEnded();
        var mode = CurrentCategory?.Mode ?? "sequential";
        var current = LstPlaylist.SelectedIndex;

        int next;
        switch (mode)
        {
            case "repeatOne":
                next = current < 0 ? 0 : current;
                break;
            case "shuffle":
                next = _playlist.Count <= 1 ? 0 : NextRandom(current);
                break;
            case "repeatAll":
                next = current + 1 >= _playlist.Count ? 0 : current + 1;
                break;
            default:
                next = current + 1;
                break;
        }

        if (next < 0 || next >= _playlist.Count)
        {
            _playingTrack = null;
            ApplySources();
            TxStatus.Text = "列表已播完";
            return;
        }

        LstPlaylist.SelectedIndex = next;
        _playingTrack = _playlist[next];
        ApplySources();
    }

    private int NextRandom(int current)
    {
        var random = new Random();
        var next = random.Next(_playlist.Count);
        if (next == current) next = (next + 1) % _playlist.Count;
        return next;
    }

    private void UpdateLevels()
    {
        if (PbA is null) return;
        PbA.Value = MeterValue(_engine.SourceLevelDb);
        PbB.Value = MeterValue(_engine.MicLevelDb);
        PbOut.Value = MeterValue(_engine.OutputLevelDb);
        TxA.Text = FormatDb(_engine.SourceLevelDb);
        TxB.Text = FormatDb(_engine.MicLevelDb);
        TxOut.Text = FormatDb(_engine.OutputLevelDb);
        TxDuck.Text = _engine.IsRunning ? $"闪避 {_engine.DuckGainDb:0.0} dB" : string.Empty;
    }

    private static double MeterValue(float db) => Math.Clamp((db + 60.0) / 60.0, 0, 1);
    private static string FormatDb(float db) => db <= -95 ? "−96 dB" : $"{db:0.0} dB";

    // ------------------------------------------------------------- controls

    private void Gain_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxSldA is null || TxSldB is null) return;
        TxSldA.Text = SldA.Value.ToString("0.00");
        TxSldB.Text = SldB.Value.ToString("0.00");
        _engine.SourceGain = (float)SldA.Value;
        _engine.MicGain = (float)SldB.Value;
        SaveSoon();
    }

    private void Fx_Changed(object sender, RoutedEventArgs e)
    {
        ApplyEffects();
        SaveSoon();
    }

    private void FxSlide_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyEffects();
        SaveSoon();
    }

    private void ApplyEffects()
    {
        if (TxACutoff is null || TxBCutoff is null || TxADrive is null || TxBDrive is null) return;
        if (TxAWind is null || TxBWind is null) return;

        TxACutoff.Text = $"{SldACutoff.Value:0}";
        TxBCutoff.Text = $"{SldBCutoff.Value:0}";
        TxADrive.Text = SldADrive.Value.ToString("0.00");
        TxBDrive.Text = SldBDrive.Value.ToString("0.00");
        TxAWind.Text = SldAWind.Value.ToString("0.00");
        TxBWind.Text = SldBWind.Value.ToString("0.00");

        var source = _engine.SourceEffects;
        if (source is not null)
        {
            source.MuffleEnabled = ChkAMuffle.IsChecked == true;
            source.RadioEnabled = ChkARadio.IsChecked == true;
            source.WindEnabled = ChkAWind.IsChecked == true;
            source.MuffleCutoff = (float)SldACutoff.Value;
            source.RadioDrive = (float)SldADrive.Value;
            source.WindAmount = (float)SldAWind.Value;
        }

        var mic = _engine.MicEffects;
        if (mic is not null)
        {
            mic.MuffleEnabled = ChkMMuffle.IsChecked == true;
            mic.RadioEnabled = ChkMRadio.IsChecked == true;
            mic.WindEnabled = ChkMWind.IsChecked == true;
            mic.MuffleCutoff = (float)SldBCutoff.Value;
            mic.RadioDrive = (float)SldBDrive.Value;
            mic.WindAmount = (float)SldBWind.Value;
        }
    }

    private EffectSettings BuildEffects(bool forSource) => forSource
        ? new EffectSettings
        {
            Muffle = ChkAMuffle.IsChecked == true,
            Radio = ChkARadio.IsChecked == true,
            Wind = ChkAWind.IsChecked == true,
            MuffleCutoff = (float)SldACutoff.Value,
            RadioDrive = (float)SldADrive.Value,
            WindAmount = (float)SldAWind.Value
        }
        : new EffectSettings
        {
            Muffle = ChkMMuffle.IsChecked == true,
            Radio = ChkMRadio.IsChecked == true,
            Wind = ChkMWind.IsChecked == true,
            MuffleCutoff = (float)SldBCutoff.Value,
            RadioDrive = (float)SldBDrive.Value,
            WindAmount = (float)SldBWind.Value
        };

    private void Duck_Changed(object sender, RoutedEventArgs e)
    {
        if (TxDepth is null) return;
        TxDepth.Text = $"{SldDepth.Value:0} dB";
        _engine.SetDucking(
            ChkDuck.IsChecked == true,
            (float)SldDepth.Value,
            -35f, 60f, 1400f, 1800f);
        SaveSoon();
    }

    private void Monitor_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (TxSldMon is null) return;
        TxSldMon.Text = SldMon.Value.ToString("0.00");
        _engine.MonitorMixGain = (float)SldMon.Value;
        SaveSoon();
    }

    private void Minimize_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SaveSoon();
    }

    private void Autostart_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SetAutostart(ChkAutostart.IsChecked == true);
        SaveSoon();
    }

    // ------------------------------------------------------------- recording

    private void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is not null)
        {
            StopRecording();
            return;
        }

        if (CmbRec.SelectedItem is not AudioDevice device)
        {
            MessageBox.Show(this, "请选择录制设备。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "SoundPal");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"rec_{DateTime.Now:MMdd_HHmmss}.wav");

            _recorder = new WavRecorder();
            _recorder.Start(device.Id, path);
            _recordTimer.Start();
            BtnRecord.Content = "停止录制";
            TxStatus.Text = $"录制中 → {path}";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "录制失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            _recorder = null;
        }
    }

    private void StopRecording()
    {
        _recordTimer.Stop();
        var recorder = _recorder;
        _recorder = null;
        if (recorder is null) return;

        var path = recorder.Path;
        try { recorder.Stop(); } finally { recorder.Dispose(); }

        BtnRecord.Content = "录制 C（10 秒）";
        TxStatus.Text = $"已保存 → {path}";
    }

    // ------------------------------------------------------------- tray / exit

    private static System.Drawing.Icon LoadAppIcon()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
                if (icon is not null) return icon;
            }
        }
        catch
        {
            // fall through to the system icon
        }

        return System.Drawing.SystemIcons.Application;
    }

    private void SetupTray()
    {
        _tray = new System.Windows.Forms.NotifyIcon
        {
            Icon = LoadAppIcon(),
            Text = "SoundPal",
            Visible = true
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("打开界面", null, (_, _) => ShowFromTray());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) =>
        {
            _reallyExit = true;
            Close();
        });

        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowFromTray();
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _saveTimer?.Stop();
        PersistSettings();

        if (!_reallyExit && ChkMinimize.IsChecked == true)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _tray?.Dispose();
        _tray = null;
        _uiTimer.Stop();
        _recordTimer.Stop();
        _recorder?.Dispose();
        _engine.Dispose();
    }

    private static void Log(string message)
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundPal");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "last-run.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}\n");
        }
        catch
        {
            // logging must never break the app
        }
    }

    private static string LaunchCommand()
    {
        var exe = Environment.ProcessPath ?? string.Empty;
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var dll = Path.Combine(AppContext.BaseDirectory, "SoundPal.dll");
            return $"\"{exe}\" \"{dll}\" --tray";
        }
        return $"\"{exe}\" --tray";
    }

    private const string AutostartKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AutostartName = "SoundPal";

    /// <summary>
    /// Move the autostart entry created by the old "AudioMixer" build over to the new name,
    /// so升级后开机自启不会丢。
    /// </summary>
    private static void RemoveLegacyAutostart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutostartKey, true);
            if (key is null) return;
            if (key.GetValue("AudioMixer") is null) return;

            key.DeleteValue("AudioMixer", false);
            key.SetValue(AutostartName, LaunchCommand());
        }
        catch
        {
            // ignore
        }
    }

    private static bool IsAutostartEnabled()    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutostartKey);
            return key?.GetValue(AutostartName) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static void SetAutostart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(AutostartKey, true);
            if (key is null) return;
            if (enabled)
            {
                key.SetValue(AutostartName, LaunchCommand());
            }
            else
            {
                key.DeleteValue(AutostartName, false);
            }
        }
        catch
        {
            // registry unavailable
        }
    }
}

public sealed record ProcessItem(int Id, string Name, string Display)
{
    public override string ToString() => Display;
}

public sealed record MonitorChoice(string Label, AudioDevice? Device)
{
    public override string ToString() => Label;
}

public sealed class CategoryItem
{
    public CategoryItem(string name, int count, int index)
    {
        Name = name;
        Count = count;
        Index = index;
    }

    public string Name { get; }
    public int Count { get; }
    public int Index { get; }

    public string Display => Count > 0 ? $"{Name}  ({Count})" : Name;
}

public sealed class Track : INotifyPropertyChanged
{
    private int _index;
    private string _durationText = "…";

    public Track(string path)
    {
        Path = path;
        Name = System.IO.Path.GetFileNameWithoutExtension(path);
    }

    public string Path { get; }
    public string Name { get; }

    public int Index
    {
        get => _index;
        set { _index = value; OnPropertyChanged(); }
    }

    public string DurationText
    {
        get => _durationText;
        set { _durationText = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
