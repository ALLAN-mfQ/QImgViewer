using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QImgViewer;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        var app = new Application { ThemeMode = ThemeMode.Dark };
        app.Run(new Viewer(args.FirstOrDefault()));
    }
}

class Settings
{
    public string Background { get; set; } = "#1E1E1E";
    public int Interval { get; set; } = 3;
    public bool Effects { get; set; } = true; // スライドショー効果全体
    public bool Blur { get; set; } = true;
    public bool Motion { get; set; } = true;
    public bool RandomTransition { get; set; } = true;
    public bool Shuffle { get; set; }
    public bool WheelZoom { get; set; } = true; // false なら画像送り
    public Dictionary<string, string> Mouse { get; set; } = new();
    public static Dictionary<string, string> DefaultMouse() => new()
    {
        ["Back"] = "Prev", ["Forward"] = "Next", ["TiltLeft"] = "Prev", ["TiltRight"] = "Next", ["Middle"] = "Pan"
    };
    public int KeyVersion { get; set; } // 初期ショートカット変更の反映用
    public Dictionary<string, string> Keys { get; set; } = new();

    // 設定は exe と同じフォルダに保存する（ほかの場所には書き込まない）
    static string FilePath => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath), "settings.json");
    static bool warned;

    // 以前の版の保存先。引き継ぎのために読み込むだけで、書き込まない
    static string OldPath(string folder) => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.ApplicationData), folder, "settings.json");

    public static Settings Load()
    {
        try
        {
            var path = new[] { FilePath, OldPath("Qviewer"), OldPath("SimpleImageViewer") }.FirstOrDefault(File.Exists);
            return path == null ? new() : JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new();
        }
        catch { return new(); }
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            if (warned) return; // 通知は1回だけ
            warned = true;
            MessageBox.Show("設定を保存できません。書き込みできるフォルダに QImgViewer を置いてください。\n" + ex.Message, "QImgViewer");
        }
    }
}

class Viewer : Window
{
    internal static readonly string[] Exts = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico", ".webp", ".heic", ".avif", ".jfif" };

    record Command(string Id, string Label, string Key, Action Run);
    readonly List<Command> commands = new();

    readonly Canvas canvas = new() { ClipToBounds = true };
    readonly Image image = new() { Stretch = Stretch.Fill };
    readonly Image previous = new() { Stretch = Stretch.Fill, Opacity = 0, IsHitTestVisible = false };
    // 動きの効果は、手動ズームと干渉しないように画像を載せる層にかける
    readonly Canvas layer = new() { IsHitTestVisible = false }, oldLayer = new() { IsHitTestVisible = false };
    readonly Random random = new();
    int lastMotion = -1, lastTransition = -1;
    readonly Queue<string> shuffled = new(); // ランダム再生でこれから表示する画像
    bool zoomOut;
    // 切り替え効果をかける層（新しい画像用と前の画像用）
    readonly Canvas stage = new(), oldStage = new();
    readonly System.Windows.Shapes.Rectangle backdrop = NewBackdrop(), oldBackdrop = NewBackdrop();
    readonly TextBlock status = new() { Padding = new Thickness(8, 4, 8, 4), Foreground = Brushes.Gainsboro };
    readonly Border statusBar;
    readonly DispatcherTimer timer = new();

    Settings cfg = Settings.Load();
    List<string> files = new();
    int index = -1;
    int openRequest;   // 古い読み込み結果を捨てるための番号
    bool loading;      // フォルダの一覧を読み込み中
    string orderNote = "";
    BitmapSource bitmap;
    double scale = 1, angle;
    bool flip, fit = true, fullscreen;
    Vector pan;
    Point dragStart;
    WindowState previousState;
    Visibility previousStatus;
    MouseButton dragButton;
    GifAnimation animation; // アニメーション GIF の再生中のみ使用
    DateTime lastTilt;

    public Viewer(string path)
    {
        Title = "QImgViewer";
        Width = 1100; Height = 750;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        AllowDrop = true;

        statusBar = new Border { Background = new SolidColorBrush(Color.FromRgb(32, 32, 32)), Child = status };
        var root = new DockPanel();
        DockPanel.SetDock(statusBar, Dock.Bottom);
        root.Children.Add(statusBar);
        root.Children.Add(canvas);
        canvas.Children.Add(oldBackdrop);
        canvas.Children.Add(backdrop);
        oldLayer.Children.Add(previous);
        layer.Children.Add(image);
        oldStage.Children.Add(oldLayer);
        stage.Children.Add(layer);
        canvas.Children.Add(oldStage);
        canvas.Children.Add(stage);
        RenderOptions.SetBitmapScalingMode(previous, BitmapScalingMode.HighQuality);
        canvas.SizeChanged += (_, _) => { SizeBackdrop(backdrop); SizeBackdrop(oldBackdrop); };
        AddArrow("＜", -1);
        AddArrow("＞", 1);
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        Content = root;
        ApplyBackground();

        DefineCommands();
        LoadKeys();
        canvas.ContextMenu = BuildMenu();
        HookEvents();

        timer.Tick += (_, _) => { if (cfg.Shuffle) ShowRandom(); else Move(1); };
        Loaded += (_, _) => { if (path != null) Open(path); else UpdateStatus(); };
    }

    // 左右の端にマウスを乗せると表示される移動ボタン
    void AddArrow(string glyph, int step)
    {
        var button = new Border
        {
            Width = 48, Height = 48, CornerRadius = new CornerRadius(24),
            Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Hidden,
            Child = new TextBlock
            {
                Text = glyph, FontSize = 24, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        // 反応する範囲は、端から幅80の縦長の領域
        var zone = new Grid { Width = 80, Background = Brushes.Transparent, Cursor = Cursors.Hand };
        zone.Children.Add(button);
        if (step < 0) Canvas.SetLeft(zone, 0); else Canvas.SetRight(zone, 0);
        canvas.SizeChanged += (_, e) => zone.Height = e.NewSize.Height;
        zone.MouseEnter += (_, _) => { if (files.Count > 1) button.Visibility = Visibility.Visible; };
        zone.MouseLeave += (_, _) => button.Visibility = Visibility.Hidden;
        zone.MouseLeftButtonDown += (_, e) => { Move(step); e.Handled = true; };
        canvas.Children.Add(zone);
    }

    void DefineCommands()
    {
        void Add(string id, string label, string key, Action run) => commands.Add(new(id, label, key, run));

        Add("Open", "開く...", "Ctrl+O", OpenDialog);
        Add("NewWindow", "新しいウィンドウ", "Ctrl+N", () => Process.Start(Environment.ProcessPath));
        Add("Next", "次の画像", "Right", () => Move(1));
        Add("Prev", "前の画像", "Left", () => Move(-1));
        Add("First", "最初の画像", "Home", () => Show(0));
        Add("Last", "最後の画像", "End", () => Show(files.Count - 1));
        Add("Reload", "一覧と並び順を再読込", "F5", () => { if (index >= 0) Open(files[index]); });
        Add("ZoomIn", "拡大", "Plus", () => Zoom(1.25));
        Add("ZoomOut", "縮小", "Minus", () => Zoom(0.8));
        Add("Fit", "ウィンドウに合わせる", "0", Fit);
        Add("Actual", "等倍 (100%)", "1", Actual);
        Add("RotateRight", "右に回転", "R", () => Rotate(90));
        Add("RotateLeft", "左に回転", "Shift+R", () => Rotate(-90));
        Add("Flip", "左右反転", "H", () => { flip = !flip; Render(); });
        Add("Slideshow", "スライドショー開始/停止", "S", ToggleSlideshow);
        Add("Shuffle", "スライドショーをランダム順にする", "Shift+S", () =>
        {
            shuffled.Clear();
            SaveSetting(s => s.Shuffle = !s.Shuffle);
        });
        Add("Effect", "スライドショー効果のオン/オフ", "T", () => SaveSetting(s => s.Effects = !s.Effects));
        Add("Fullscreen", "全画面表示", "F11", ToggleFullscreen);
        Add("Status", "情報バー表示/非表示", "I",
            () => statusBar.Visibility = statusBar.IsVisible ? Visibility.Collapsed : Visibility.Visible);
        Add("Copy", "画像をコピー", "Ctrl+C", () => { if (bitmap != null) Clipboard.SetImage(bitmap); });
        Add("CopyPath", "ファイルパスをコピー", "Ctrl+Shift+C", () => { if (index >= 0) Clipboard.SetText(files[index]); });
        Add("Explorer", "エクスプローラーで表示", "E",
            () => { if (index >= 0) Process.Start("explorer.exe", $"/select,\"{files[index]}\""); });
        Add("Delete", "ごみ箱へ移動", "Delete", DeleteCurrent);
        Add("Shortcuts", "ショートカット設定...", "Ctrl+K", EditShortcuts);
        Add("Exit", "閉じる", "Esc", Close);
    }

    // settings.json の Keys を編集するとショートカットを変更できる
    void LoadKeys()
    {
        foreach (var c in commands) cfg.Keys.TryAdd(c.Id, c.Key);
        foreach (var m in Settings.DefaultMouse()) cfg.Mouse.TryAdd(m.Key, m.Value);
        if (cfg.KeyVersion < 1)
        {
            if (cfg.Keys["Exit"] == "Ctrl+W") cfg.Keys["Exit"] = "Esc";
            cfg.KeyVersion = 1;
        }
        if (cfg.KeyVersion < 2)
        {
            if (cfg.Mouse["Middle"] == "") cfg.Mouse["Middle"] = "Pan";
            cfg.KeyVersion = 2;
        }
        cfg.Save();
    }

    ContextMenu BuildMenu()
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Action run, string gesture = "")
        {
            var m = new MenuItem { Header = header, InputGestureText = gesture };
            if (run != null) m.Click += (_, _) => run();
            return m;
        }

        // 有効な項目にチェックマークを付ける（メニューを開くたびに更新）
        void Check(MenuItem m, Func<bool> on) =>
            menu.Opened += (_, _) => m.Icon = on() ? new TextBlock { Text = "✓" } : null;

        foreach (var c in commands)
        {
            if (c.Id is "Next" or "ZoomIn" or "Slideshow" or "Copy" or "Exit") menu.Items.Add(new Separator());
            var entry = Item(c.Label, c.Run, cfg.Keys[c.Id]);
            if (c.Id == "Shuffle") Check(entry, () => cfg.Shuffle);
            if (c.Id == "Effect") Check(entry, () => cfg.Effects);
            if (c.Id == "Slideshow") Check(entry, () => timer.IsEnabled);
            if (c.Id == "Status") Check(entry, () => statusBar.Visibility == Visibility.Visible);
            if (c.Id == "Fullscreen") Check(entry, () => fullscreen);
            menu.Items.Add(entry);
        }

        var interval = Item("スライドショー間隔", null);
        foreach (var sec in new[] { 3, 5, 10, 20 })
        {
            var choice = Item($"{sec} 秒", () => SaveSetting(s => s.Interval = sec));
            Check(choice, () => cfg.Interval == sec);
            interval.Items.Add(choice);
        }

        var presets = new[] { 3, 5, 10, 20 };
        var custom = Item("秒数を指定...", () =>
        {
            if (AskSeconds() is int sec) SaveSetting(s => s.Interval = sec);
        });
        Check(custom, () => !presets.Contains(cfg.Interval));
        menu.Opened += (_, _) => custom.Header = presets.Contains(cfg.Interval)
            ? "秒数を指定..." : $"秒数を指定...（現在 {cfg.Interval} 秒）";
        interval.Items.Add(custom);

        var effect = Item("スライドショー効果", null);
        void Toggle(string name, Func<Settings, bool> get, Action<Settings> flipValue)
        {
            var choice = Item(name, () => SaveSetting(flipValue));
            Check(choice, () => get(cfg));
            effect.Items.Add(choice);
        }
        // 切り替え方法はどちらか一方を選ぶ
        Toggle("切り替え効果", c => c.RandomTransition, c => c.RandomTransition = true);
        Toggle("フェードのみ", c => !c.RandomTransition, c => c.RandomTransition = false);
        effect.Items.Add(new Separator());
        Toggle("背景をぼかす", c => c.Blur, c => c.Blur = !c.Blur);
        Toggle("移動効果", c => c.Motion, c => c.Motion = !c.Motion);

        var back = Item("背景色", null);
        foreach (var (name, hex) in new[] { ("ダーク", "#1E1E1E"), ("黒", "#000000"), ("グレー", "#808080"), ("白", "#FFFFFF") })
        {
            var choice = Item(name, () => SaveSetting(s => s.Background = hex));
            Check(choice, () => cfg.Background == hex);
            back.Items.Add(choice);
        }
        back.Items.Add(Item("その他の色...", () =>
        {
            using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                SaveSetting(s => s.Background = $"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}");
        }));

        menu.Items.Insert(menu.Items.Count - 3, interval);
        menu.Items.Insert(menu.Items.Count - 3, effect);
        menu.Items.Insert(menu.Items.Count - 3, back);
        return menu;
    }

    // スライドショー間隔の入力画面。キャンセル時は null
    int? AskSeconds()
    {
        var box = new TextBox { Text = cfg.Interval.ToString(), Margin = new Thickness(0, 8, 0, 12) };
        InputMethod.SetIsInputMethodEnabled(box, false); // 半角で入力できるようにする
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 80 };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = "表示する秒数（1～3600）" });
        panel.Children.Add(box);
        panel.Children.Add(buttons);

        var dialog = new Window
        {
            Title = "スライドショー間隔", Content = panel, Owner = this, Width = 300,
            SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        int? result = null;
        ok.Click += (_, _) =>
        {
            if (int.TryParse(box.Text, out int value) && value is >= 1 and <= 3600)
            {
                result = value;
                dialog.Close();
            }
            else
            {
                MessageBox.Show(dialog, "1～3600 の整数を入力してください。");
                box.Focus();
                box.SelectAll();
            }
        };
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        dialog.ShowDialog();
        return result;
    }

    void SaveSetting(Action<Settings> change)
    {
        var latest = Settings.Load(); // 他のウィンドウや手動編集の内容を残す
        foreach (var k in cfg.Keys) latest.Keys.TryAdd(k.Key, k.Value);
        latest.KeyVersion = cfg.KeyVersion;
        change(latest);
        latest.Save();
        cfg.Keys = latest.Keys;
        foreach (var m in Settings.DefaultMouse()) latest.Mouse.TryAdd(m.Key, m.Value);
        cfg.Mouse = latest.Mouse;
        cfg.WheelZoom = latest.WheelZoom;
        cfg.Background = latest.Background;
        cfg.Interval = latest.Interval;
        (cfg.Effects, cfg.Blur, cfg.Motion) = (latest.Effects, latest.Blur, latest.Motion);
        cfg.RandomTransition = latest.RandomTransition;
        cfg.Shuffle = latest.Shuffle;
        if (!cfg.Effects || !cfg.Motion) layer.RenderTransform = oldLayer.RenderTransform = Transform.Identity;
        UpdateBackdrop();
        ApplyBackground();
        timer.Interval = TimeSpan.FromSeconds(Math.Max(1, cfg.Interval));
    }

    void ApplyBackground()
    {
        try { canvas.Background = (Brush)new BrushConverter().ConvertFromString(cfg.Background); }
        catch { canvas.Background = Brushes.Black; }
    }

    void HookEvents()
    {
        PreviewKeyDown += (_, e) =>
        {
            var key = RealKey(e);
            // Esc はスライドショー停止、全画面解除を優先する
            if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && (timer.IsEnabled || fullscreen))
            {
                if (timer.IsEnabled) ToggleSlideshow();
                else ToggleFullscreen();
                e.Handled = true;
                return;
            }
            var pressed = KeyText(key);
            var cmd = commands.FirstOrDefault(c =>
                string.Equals(cfg.Keys[c.Id], pressed, StringComparison.OrdinalIgnoreCase));
            if (cmd != null) { e.Handled = true; cmd.Run(); }
        };

        canvas.MouseWheel += (_, e) =>
        {
            // Ctrl を押している間は、もう一方の動作になる
            if (cfg.WheelZoom ^ Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                Zoom(e.Delta > 0 ? 1.2 : 1 / 1.2);
            else Move(e.Delta > 0 ? -1 : 1);
        };
        canvas.MouseDown += (_, e) =>
        {
            var button = e.ChangedButton switch
            {
                MouseButton.Middle => "Middle",
                MouseButton.XButton1 => "Back",
                MouseButton.XButton2 => "Forward",
                _ => null
            };
            if (button == null)
            {
                if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2) ToggleFullscreen();
                return;
            }
            e.Handled = true;
            if (cfg.Mouse.GetValueOrDefault(button) != "Pan") { RunMouse(button); return; }
            dragButton = e.ChangedButton;
            dragStart = e.GetPosition(canvas);
            canvas.CaptureMouse();
            canvas.Cursor = Cursors.SizeAll;
        };
        canvas.MouseMove += (_, e) =>
        {
            if (!canvas.IsMouseCaptured) return;
            var p = e.GetPosition(canvas);
            if (p == dragStart) return;
            pan += p - dragStart;
            dragStart = p;
            fit = false;
            Render();
        };
        canvas.MouseUp += (_, e) =>
        {
            if (e.ChangedButton == dragButton && canvas.IsMouseCaptured) canvas.ReleaseMouseCapture();
        };
        canvas.LostMouseCapture += (_, _) => canvas.Cursor = null;
        // 左右チルトは WPF のイベントがないため、ウィンドウメッセージで受け取る
        SourceInitialized += (_, _) =>
            ((HwndSource)PresentationSource.FromVisual(this)).AddHook(WindowMessage);
        canvas.SizeChanged += (_, _) => { if (fit) Fit(); else Render(); };
        Drop += (_, e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } f) Open(f[0]);
        };
    }

    void RunMouse(string button) =>
        commands.FirstOrDefault(c => c.Id == cfg.Mouse.GetValueOrDefault(button))?.Run();

    IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEHWHEEL = 0x020E;
        if (message != WM_MOUSEHWHEEL) return IntPtr.Zero;
        handled = true;
        int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
        // 倒している間は連続して届くので、間隔を空ける
        if (delta != 0 && DateTime.UtcNow - lastTilt > TimeSpan.FromMilliseconds(300))
        {
            lastTilt = DateTime.UtcNow;
            var button = delta > 0 ? "TiltRight" : "TiltLeft";
            Dispatcher.InvokeAsync(() => RunMouse(button));
        }
        return IntPtr.Zero;
    }

    // Alt や日本語入力がオンの場合も、押されたキーを取り出す
    static Key RealKey(KeyEventArgs e) =>
        e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;

    void EditShortcuts()
    {
        if (timer.IsEnabled) ToggleSlideshow();
        var keys = new Dictionary<string, string>(cfg.Keys); // OK を押すまで反映しない
        var buttons = new Dictionary<string, Button>();
        string waiting = null; // キー入力を待っている機能

        void Refresh()
        {
            foreach (var (id, b) in buttons)
                b.Content = id == waiting ? "キーを押してください" : keys[id] == "" ? "（なし）" : keys[id];
        }

        var rows = new StackPanel();
        foreach (var c in commands)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 8, 2) };
            var clear = new Button { Content = "解除", Margin = new Thickness(4, 0, 0, 0) };
            var assign = new Button { Width = 160 };
            clear.Click += (_, _) => { keys[c.Id] = ""; waiting = null; Refresh(); };
            assign.Click += (_, _) => { waiting = c.Id; Refresh(); };
            buttons[c.Id] = assign;
            DockPanel.SetDock(clear, Dock.Right);
            DockPanel.SetDock(assign, Dock.Right);
            row.Children.Add(clear);
            row.Children.Add(assign);
            row.Children.Add(new TextBlock { Text = c.Label.TrimEnd('.'), VerticalAlignment = VerticalAlignment.Center });
            rows.Children.Add(row);
        }

        var reset = new Button { Content = "初期設定に戻す" };
        var ok = new Button { Content = "OK", MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 80 };
        var bottom = new DockPanel { Margin = new Thickness(0, 12, 0, 0), LastChildFill = false };
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(ok, Dock.Right);
        bottom.Children.Add(reset);
        bottom.Children.Add(cancel);
        bottom.Children.Add(ok);

        var root = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        var mouse = new Dictionary<string, string>(cfg.Mouse);
        var mouseRows = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        ComboBox AddRow(string label)
        {
            var box = new ComboBox { Width = 240 };
            var row = new DockPanel { Margin = new Thickness(0, 4, 8, 4) };
            DockPanel.SetDock(box, Dock.Right);
            row.Children.Add(box);
            row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
            mouseRows.Children.Add(row);
            return box;
        }

        var wheel = AddRow("ホイール回転");
        wheel.Items.Add("ズーム");
        wheel.Items.Add("画像送り");
        wheel.SelectedIndex = cfg.WheelZoom ? 0 : 1;

        var selectors = new Dictionary<string, ComboBox>();
        foreach (var (id, label) in new[] { ("Back", "戻るボタン"), ("Forward", "進むボタン"),
            ("TiltLeft", "左チルト"), ("TiltRight", "右チルト"), ("Middle", "中央ボタン") })
        {
            var box = AddRow(label);
            box.Items.Add(new ComboBoxItem { Content = "（なし）", Tag = "" });
            if (id is "Back" or "Forward" or "Middle") // ドラッグできるボタンだけ
                box.Items.Add(new ComboBoxItem { Content = "パン（ドラッグで移動）", Tag = "Pan" });
            foreach (var c in commands)
                box.Items.Add(new ComboBoxItem { Content = c.Label.TrimEnd('.'), Tag = c.Id });
            box.SelectionChanged += (_, _) => { if (box.SelectedItem is ComboBoxItem item) mouse[id] = (string)item.Tag; };
            selectors[id] = box;
        }
        void SelectMouse()
        {
            foreach (var (id, box) in selectors)
                box.SelectedItem = box.Items.Cast<ComboBoxItem>().FirstOrDefault(x => (string)x.Tag == mouse[id]);
        }
        SelectMouse();
        mouseRows.Children.Add(new TextBlock
        {
            Text = "Ctrl＋ホイールは、ホイール回転のもう一方の動作になります。\n左右チルトは、長押しすると割り当てた機能を繰り返します。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0)
        });

        var tabs = new TabControl();
        tabs.Items.Add(new TabItem
        {
            Header = "キーボード",
            Content = new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        });
        var mouseTab = new TabItem { Header = "マウス", Content = mouseRows };
        mouseTab.GotFocus += (_, _) => { if (waiting != null) { waiting = null; Refresh(); } };
        tabs.Items.Add(mouseTab);
        root.Children.Add(tabs);

        var dialog = new Window
        {
            Title = "ショートカット設定", Content = root, Owner = this, Width = 520, Height = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (waiting == null) return;
            e.Handled = true;
            var key = RealKey(e);
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin) return;
            var text = KeyText(key);
            // 同じキーを使っていた機能は解除する
            foreach (var id in keys.Keys.ToList())
                if (string.Equals(keys[id], text, StringComparison.OrdinalIgnoreCase)) keys[id] = "";
            keys[waiting] = text;
            waiting = null;
            Refresh();
        };
        reset.Click += (_, _) =>
        {
            foreach (var c in commands) keys[c.Id] = c.Key;
            mouse = Settings.DefaultMouse();
            wheel.SelectedIndex = 0;
            SelectMouse();
            waiting = null;
            Refresh();
        };
        ok.Click += (_, _) =>
        {
            SaveSetting(s =>
            {
                s.Keys = keys;
                s.Mouse = mouse;
                s.WheelZoom = wheel.SelectedIndex == 0;
            });
            canvas.ContextMenu = BuildMenu(); // メニューの表示を更新
            dialog.Close();
        };
        Refresh();
        dialog.ShowDialog();
    }

    static string KeyText(Key key)
    {
        string name = key switch
        {
            >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
            >= Key.NumPad0 and <= Key.NumPad9 => ((int)(key - Key.NumPad0)).ToString(),
            Key.OemPlus or Key.Add => "Plus",
            Key.OemMinus or Key.Subtract => "Minus",
            Key.Return => "Enter",
            Key.Escape => "Esc",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            _ => key.ToString()
        };
        var m = Keyboard.Modifiers;
        // 日本語配列では「+」に Shift が必要なため無視する
        bool shift = m.HasFlag(ModifierKeys.Shift) && name is not ("Plus" or "Minus");
        return (m.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (shift ? "Shift+" : "")
             + (m.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") + name;
    }

    void OpenDialog()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "画像|" + string.Join(";", Exts.Select(x => "*" + x)) + "|すべて|*.*"
        };
        if (dlg.ShowDialog(this) == true) Open(dlg.FileName);
    }

    // 先に画像を表示し、フォルダの一覧と並び順は裏側で読み込む
    void Open(string path)
    {
        path = Path.GetFullPath(path);
        bool isDir = Directory.Exists(path);
        int request = ++openRequest;
        loading = true;
        shuffled.Clear();
        files = isDir ? new() : new() { path };
        orderNote = "並び順: 読み込み中…";
        Show(0);
        if (isDir) status.Text = "読み込み中…";

        // エクスプローラーの情報取得には STA スレッドが必要
        var thread = new Thread(() =>
        {
            List<string> list = null;
            string note = "", error = null;
            try
            {
                list = ExplorerOrder.Get(path, isDir, out var reason);
                note = $"並び順: エクスプローラー（{reason}）";
                if (list == null)
                {
                    note = $"並び順: 名前（{reason}）";
                    list = Directory.EnumerateFiles(isDir ? path : Path.GetDirectoryName(path)).ToList();
                    list.Sort(ExplorerOrder.StrCmpLogicalW);
                }
                list = list.Where(f => Exts.Contains(Path.GetExtension(f).ToLowerInvariant())).ToList();
            }
            catch (Exception ex) { error = ex.Message; }
            Dispatcher.InvokeAsync(() => ApplyList(request, list, note, error));
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    void ApplyList(int request, List<string> list, string note, string error)
    {
        if (request != openRequest) return; // 読み込み中に別の画像が開かれた
        loading = false;
        orderNote = note;
        if (error != null) { UpdateStatus(); MessageBox.Show(this, error); return; }

        var current = index >= 0 ? files[index] : null;
        files = list;
        if (current == null) { Show(0); return; }
        int i = files.FindIndex(f => f.Equals(current, StringComparison.OrdinalIgnoreCase));
        if (i < 0) { files.Insert(0, current); i = 0; }
        index = i; // 表示中の画像は読み直さない（ズーム状態を保つ）
        UpdateStatus();
    }

    void Move(int step)
    {
        if (files.Count > 1) Show((index + step + files.Count) % files.Count);
    }

    // 全画像を一巡するまで、同じ画像は選ばない
    void ShowRandom()
    {
        if (files.Count < 2) return;
        if (shuffled.Count == 0)
            foreach (var f in files.Where((_, n) => n != index).OrderBy(_ => random.Next()))
                shuffled.Enqueue(f);
        int i = files.IndexOf(shuffled.Dequeue());
        if (i >= 0) Show(i);
    }

    void Show(int i)
    {
        // 切り替え前の画像を残して、重ねながら消す
        previous.Source = image.Source;
        oldLayer.RenderTransform = layer.RenderTransform.CloneCurrentValue(); // 動きの途中の状態を引き継ぐ
        previous.Width = image.Width;
        previous.Height = image.Height;
        previous.RenderTransform = image.RenderTransform;
        animation?.Stop();
        animation = null;
        bitmap = null;
        image.Source = null;
        index = files.Count == 0 ? -1 : Math.Clamp(i, 0, files.Count - 1);
        angle = 0; flip = false;
        if (index >= 0)
        {
            try
            {
                using var stream = File.OpenRead(files[index]); // 読込後はファイルを解放
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                var frame = decoder.Frames[0];
                if (decoder is GifBitmapDecoder && decoder.Frames.Count > 1) animation = new GifAnimation(decoder);
                bitmap = animation?.Bitmap ?? (BitmapSource)frame;
                angle = ExifAngle(frame);
                image.Source = bitmap;
                image.Width = bitmap.PixelWidth;
                image.Height = bitmap.PixelHeight;
            }
            catch (Exception) { bitmap = null; }
        }
        Fit();
        UpdateBackdrop();
        StartMotion();
        if (timer.IsEnabled && cfg.Effects)
        {
            StartTransition();
        }
        else StopFade();
    }

    void ResetStages()
    {
        stage.RenderTransform = oldStage.RenderTransform = Transform.Identity;
        stage.Clip = null;
    }

    void StartTransition()
    {
        ResetStages();
        int kind = 0; // 0:フェード 1:スライド 2:ズーム 3:ワイプ
        if (cfg.RandomTransition)
        {
            do kind = random.Next(4); while (kind == lastTransition);
            lastTransition = kind;
        }

        var time = TimeSpan.FromSeconds(0.9);
        var ease = new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut
        };
        System.Windows.Media.Animation.DoubleAnimation Animate(double a, double b) =>
            new(a, b, time) { EasingFunction = ease };

        FadeTo(previous, 1, 0);
        if (kind != 3) FadeTo(image, 0, 1);
        else image.BeginAnimation(OpacityProperty, null);

        if (kind == 1) // 横にすべりながら入れ替わる
        {
            double distance = canvas.ActualWidth * 0.25;
            var next = new TranslateTransform();
            var old = new TranslateTransform();
            stage.RenderTransform = next;
            oldStage.RenderTransform = old;
            next.BeginAnimation(TranslateTransform.XProperty, Animate(distance, 0));
            old.BeginAnimation(TranslateTransform.XProperty, Animate(0, -distance));
        }
        else if (kind == 2) // 少し小さい状態から手前に現れる
        {
            var grow = new ScaleTransform(1, 1, Center.X, Center.Y);
            stage.RenderTransform = grow;
            grow.BeginAnimation(ScaleTransform.ScaleXProperty, Animate(0.9, 1));
            grow.BeginAnimation(ScaleTransform.ScaleYProperty, Animate(0.9, 1));
        }
        else if (kind == 3) // 左から右へ拭き取るように表示
        {
            double w = canvas.ActualWidth, h = canvas.ActualHeight;
            var clip = new RectangleGeometry(new Rect(0, 0, w, h));
            stage.Clip = clip;
            var reveal = new System.Windows.Media.Animation.RectAnimation(
                new Rect(0, 0, 0, h), new Rect(0, 0, w, h), time) { EasingFunction = ease };
            reveal.Completed += (_, _) => { if (stage.Clip == clip) stage.Clip = null; };
            clip.BeginAnimation(RectangleGeometry.RectProperty, reveal);
        }
    }

    void StartMotion()
    {
        layer.RenderTransform = Transform.Identity;
        layer.CacheMode = null;
        if (!timer.IsEnabled || !cfg.Effects || !cfg.Motion || bitmap == null) return;

        int kind;
        // ズーム（イン・アウト交互）と平行移動を半々にする
        if (random.Next(2) == 0)
        {
            zoomOut = !zoomOut;
            kind = zoomOut ? 1 : 0;
        }
        else
        {
            do kind = random.Next(2, 6); while (kind == lastMotion);
        }
        lastMotion = kind;

        double dx = canvas.ActualWidth * 0.01, dy = canvas.ActualHeight * 0.01;
        var (from, to, start, end) = kind switch
        {
            0 => (1.0, 1.06, new Vector(), new Vector()),            // ズームイン
            1 => (1.06, 1.0, new Vector(), new Vector()),            // ズームアウト
            2 => (1.048, 1.048, new Vector(dx, 0), new Vector(-dx, 0)), // 左へ
            3 => (1.048, 1.048, new Vector(-dx, 0), new Vector(dx, 0)), // 右へ
            4 => (1.048, 1.048, new Vector(0, dy), new Vector(0, -dy)), // 上へ
            _ => (1.048, 1.048, new Vector(0, -dy), new Vector(0, dy))  // 下へ
        };

        var zoom = new ScaleTransform(from, from, Center.X, Center.Y);
        var move = new TranslateTransform(start.X, start.Y);
        layer.RenderTransform = new TransformGroup { Children = { zoom, move } };
        // 描画結果をキャッシュし、元の大きな画像を毎フレーム縮小しないようにする
        if (fit) layer.CacheMode = new BitmapCache(Math.Max(from, to));

        var time = TimeSpan.FromSeconds(Math.Max(1, cfg.Interval) + 1); // 切り替え中も止まらない長さ
        System.Windows.Media.Animation.DoubleAnimation Animate(double a, double b)
        {
            var animation = new System.Windows.Media.Animation.DoubleAnimation(a, b, time);
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(animation, 60);
            return animation;
        }
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, Animate(from, to));
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, Animate(from, to));
        move.BeginAnimation(TranslateTransform.XProperty, Animate(start.X, end.X));
        move.BeginAnimation(TranslateTransform.YProperty, Animate(start.Y, end.Y));
    }

    static void FadeTo(UIElement target, double from, double to) =>
        target.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(
            from, to, TimeSpan.FromSeconds(0.8)));

    void StopFade()
    {
        image.BeginAnimation(OpacityProperty, null);
        previous.BeginAnimation(OpacityProperty, null);
        previous.Source = null;
        ResetStages();
    }

    // 小さなサイズで一度だけぼかして画像にする（表示中の GPU 負荷を抑える）
    BitmapSource PreBlur(BitmapSource source)
    {
        const int width = 320, margin = 20;
        double screenWidth = canvas.ActualWidth + 120;
        int height = Math.Max(1, (int)(width * (canvas.ActualHeight + 120) / screenWidth));

        var picture = new System.Windows.Shapes.Rectangle
        {
            Fill = new ImageBrush(source) { Stretch = Stretch.UniformToFill },
            Effect = new System.Windows.Media.Effects.BlurEffect { Radius = 40 * width / screenWidth }
        };
        var area = new Rect(-margin, -margin, width + margin * 2, height + margin * 2);
        picture.Measure(area.Size);
        picture.Arrange(area);

        var result = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        result.Render(picture);
        result.Freeze();
        return result;
    }

    static System.Windows.Shapes.Rectangle NewBackdrop() => new()
    {
        Opacity = 0, IsHitTestVisible = false
    };

    // ぼかしの縁が見えないように、画面より一回り大きくする
    void SizeBackdrop(FrameworkElement b)
    {
        Canvas.SetLeft(b, -60);
        Canvas.SetTop(b, -60);
        b.Width = canvas.ActualWidth + 120;
        b.Height = canvas.ActualHeight + 120;
    }

    void UpdateBackdrop()
    {
        oldBackdrop.Fill = backdrop.Fill;
        backdrop.Fill = null;
        if (timer.IsEnabled && cfg.Effects && cfg.Blur && bitmap != null)
        {
            // 縮小した画像を使うと軽く、ぼけ方も自然になる
            double k = Math.Min(1, 200.0 / Math.Max(bitmap.PixelWidth, bitmap.PixelHeight));
            var small = new TransformedBitmap(bitmap, new ScaleTransform(k, k));
            var turned = new TransformedBitmap(small, new RotateTransform(angle));
            backdrop.Fill = new ImageBrush(PreBlur(turned)) { Stretch = Stretch.UniformToFill };
            SizeBackdrop(backdrop);
            SizeBackdrop(oldBackdrop);
            FadeTo(oldBackdrop, oldBackdrop.Fill == null ? 0 : 0.2, 0);
            FadeTo(backdrop, 0, 0.2);
        }
        else oldBackdrop.Fill = null;
    }

    static double ExifAngle(BitmapFrame frame)
    {
        try
        {
            var value = (frame.Metadata as BitmapMetadata)?.GetQuery("/app1/ifd/{ushort=274}");
            return value is ushort o ? o switch { 3 => 180, 6 => 90, 8 => 270, _ => 0 } : 0;
        }
        catch { return 0; }
    }

    Point Center => new(canvas.ActualWidth / 2, canvas.ActualHeight / 2);
    double PixelScale => 1 / VisualTreeHelper.GetDpi(this).DpiScaleX;

    void Fit()
    {
        fit = true; pan = default;
        if (bitmap != null && canvas.ActualWidth > 0 && canvas.ActualHeight > 0)
        {
            bool side = angle % 180 != 0;
            double w = side ? bitmap.PixelHeight : bitmap.PixelWidth;
            double h = side ? bitmap.PixelWidth : bitmap.PixelHeight;
            // 小さい画像も拡大してウィンドウに合わせる
            scale = Math.Min(canvas.ActualWidth / w, canvas.ActualHeight / h);
        }
        Render();
    }

    void Actual() { fit = false; pan = default; scale = PixelScale; Render(); }

    void Zoom(double factor)
    {
        if (bitmap == null) return;
        double next = Math.Clamp(scale * factor, 0.02, 50);
        scale = next; // pan を変えないので、画像の中央を原点に拡大縮小する
        fit = false;
        Render();
    }

    void Rotate(double degrees)
    {
        angle = (angle + (flip ? -degrees : degrees) + 360) % 360;
        if (fit) Fit(); else Render();
    }

    void Render()
    {
        if (!fit) layer.CacheMode = null; // 手動で拡大中は画質を優先する
        if (bitmap != null)
        {
            var m = Matrix.Identity;
            m.Translate(-bitmap.PixelWidth / 2.0, -bitmap.PixelHeight / 2.0);
            m.Scale(scale, scale);
            m.Rotate(angle);
            m.Scale(flip ? -1 : 1, 1);
            m.Translate(Center.X + pan.X, Center.Y + pan.Y);
            image.RenderTransform = new MatrixTransform(m);
        }
        UpdateStatus();
    }

    void UpdateStatus()
    {
        if (index < 0)
        {
            status.Text = "画像をドラッグ＆ドロップ、または Ctrl+O で開く（右クリックでメニュー）";
            Title = "QImgViewer";
            return;
        }
        var name = Path.GetFileName(files[index]);
        var info = bitmap == null ? "読み込めません"
            : $"{bitmap.PixelWidth} × {bitmap.PixelHeight}　{scale / PixelScale:P0}";
        status.Text = $"{index + 1} / {files.Count}　{name}　{info}　{orderNote}" + (timer.IsEnabled ? (cfg.Shuffle ? "　▶ スライドショー（ランダム）" : "　▶ スライドショー") : "");
        Title = $"{name} - QImgViewer";
    }

    void ToggleSlideshow()
    {
        timer.Interval = TimeSpan.FromSeconds(Math.Max(1, cfg.Interval));
        timer.IsEnabled = !timer.IsEnabled;
        if (!timer.IsEnabled) StopFade();
        StartMotion(); // 停止時は元の位置に戻る
        UpdateBackdrop();
        UpdateStatus();
    }

    void ToggleFullscreen()
    {
        fullscreen = !fullscreen;
        if (fullscreen)
        {
            previousState = WindowState;
            WindowState = WindowState.Normal; // タスクバーを覆うため一度戻す
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            previousStatus = statusBar.Visibility;
            statusBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = previousState;
            statusBar.Visibility = previousStatus;
        }
    }

    void DeleteCurrent()
    {
        if (index < 0 || loading) return;
        if (timer.IsEnabled) ToggleSlideshow();
        var path = files[index];
        if (MessageBox.Show(this, $"ごみ箱へ移動しますか？\n{Path.GetFileName(path)}", "確認",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            files.RemoveAt(index);
            Show(index);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); }
    }
}

// 開いているエクスプローラーから、画面の表示順でファイル一覧を取得する
static class ExplorerOrder
{
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    public static extern int StrCmpLogicalW(string a, string b);

    // 開いているエクスプローラーの並び替え条件を取得し、同じ順に並べる。
    // 成功時の reason には並び替えの列名が入る
    public static List<string> Get(string target, bool isDir, out string reason)
    {
        var dir = isDir ? target : Path.GetDirectoryName(target);
        reason = "対象フォルダを開いたエクスプローラーがありません";
        var step = "起動";
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
            dynamic windows = shell.Windows();
            int total = windows.Count;
            for (int n = 0; n < total; n++)
            {
                try
                {
                    step = "ウィンドウ確認";
                    dynamic window = windows.Item(n);
                    dynamic view = window.Document;
                    dynamic folder = view.Folder;
                    string shown = folder.Self.Path;
                    if (!string.Equals(shown.TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        // ライブラリはパスが異なるため、中の画像でも照合する
                        if (isDir) continue;
                        dynamic found = folder.ParseName(Path.GetFileName(target));
                        if (found == null || !string.Equals((string)found.Path, target, StringComparison.OrdinalIgnoreCase))
                            continue;
                    }

                    step = "並び替え条件の取得";
                    string columns = view.SortColumns; // 例: prop:-System.DateModified;
                    var keys = columns.Split(';', StringSplitOptions.RemoveEmptyEntries)
                        .Select(c => c.Replace("prop:", "").Trim())
                        .Select(c => (Name: c.TrimStart('-'), Sign: c.StartsWith('-') ? -1 : 1))
                        .ToList();

                    step = "並び替え";
                    var list = Sort((object)folder, dir, keys);
                    reason = columns.Replace("prop:", "").Replace("System.", "").TrimEnd(';');
                    return list;
                }
                catch (Exception ex) { reason = $"取得エラー（{step}）: {ex.Message}"; }
            }
        }
        catch (Exception ex) { reason = $"取得エラー（{step}）: {ex.Message}"; }
        return null;
    }

    static List<string> Sort(object shellFolder, string dir, List<(string Name, int Sign)> keys)
    {
        dynamic folder = shellFolder;
        var rows = new List<(string Path, object[] Values)>();
        foreach (var file in new DirectoryInfo(dir).EnumerateFiles())
        {
            // 画像以外は情報を読まない
            if (!Viewer.Exts.Contains(file.Extension.ToLowerInvariant())) continue;

            dynamic item = null; // 必要なときだけ取得する（時間がかかるため）
            object Property(string key)
            {
                if ((object)item == null) item = folder.ParseName(file.Name);
                return (object)item == null ? null : (object)item.ExtendedProperty(key);
            }

            var values = new object[keys.Count];
            for (int k = 0; k < keys.Count; k++)
            {
                // ファイル一覧だけで分かる項目は、そのまま使う
                values[k] = keys[k].Name switch
                {
                    "System.ItemNameDisplay" => file.Name,
                    "System.DateModified" => (object)file.LastWriteTimeUtc,
                    "System.DateCreated" => file.CreationTimeUtc,
                    "System.Size" => (ulong)file.Length,
                    _ => Property(keys[k].Name)
                };
                // 「日付」列が取れない場合は、撮影日時、更新日時の順で代用する
                if (keys[k].Name == "System.ItemDate" && values[k] is not DateTime)
                {
                    object taken = Property("System.Photo.DateTaken");
                    values[k] = taken is DateTime ? taken : file.LastWriteTimeUtc;
                }
            }
            rows.Add((file.FullName, values));
        }
        rows.Sort((a, b) =>
        {
            for (int k = 0; k < keys.Count; k++)
            {
                int result = Compare(a.Values[k], b.Values[k]) * keys[k].Sign;
                if (result != 0) return result;
            }
            return StrCmpLogicalW(a.Path, b.Path);
        });
        return rows.Select(r => r.Path).ToList();
    }

    static int Compare(object a, object b)
    {
        if (a is string[] x) a = string.Join(";", x);
        if (b is string[] y) b = string.Join(";", y);
        if (a == null || b == null) return (a == null ? 0 : 1) - (b == null ? 0 : 1);
        if (a is not string && a.GetType() == b.GetType() && a is IComparable c) return c.CompareTo(b);
        return StrCmpLogicalW(a.ToString(), b.ToString());
    }
}

// アニメーション GIF は、差分のコマを重ね合わせながら再生する
class GifAnimation
{
    readonly BitmapDecoder decoder;
    readonly DispatcherTimer timer = new(DispatcherPriority.Render);
    readonly int width, height;
    readonly byte[] pixels;  // 合成結果 (BGRA)
    byte[] backup;           // 「直前の状態に戻す」用
    Int32Rect lastRect;
    int index, lastDisposal;

    public WriteableBitmap Bitmap { get; }

    public GifAnimation(BitmapDecoder source)
    {
        decoder = source;
        width = Query(decoder.Metadata, "/logscrdesc/Width", decoder.Frames[0].PixelWidth);
        height = Query(decoder.Metadata, "/logscrdesc/Height", decoder.Frames[0].PixelHeight);
        pixels = new byte[width * height * 4];
        Bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        timer.Tick += (_, _) =>
        {
            index = (index + 1) % decoder.Frames.Count;
            try { DrawFrame(); }
            catch { timer.Stop(); } // 壊れたコマがあれば停止
        };
        DrawFrame();
        timer.Start();
    }

    public void Stop() => timer.Stop();

    static int Query(object metadata, string query, int fallback)
    {
        try
        {
            var value = (metadata as BitmapMetadata)?.GetQuery(query);
            return value == null ? fallback : Convert.ToInt32(value);
        }
        catch { return fallback; }
    }

    void DrawFrame()
    {
        // 前のコマの後始末
        if (index == 0) Array.Clear(pixels);
        else if (lastDisposal == 2) // 範囲を透明に戻す
            for (int y = 0; y < lastRect.Height; y++)
                Array.Clear(pixels, ((lastRect.Y + y) * width + lastRect.X) * 4, lastRect.Width * 4);
        else if (lastDisposal == 3 && backup != null) backup.CopyTo(pixels, 0);

        var frame = decoder.Frames[index];
        int left = Math.Min(Query(frame.Metadata, "/imgdesc/Left", 0), width);
        int top = Math.Min(Query(frame.Metadata, "/imgdesc/Top", 0), height);
        lastRect = new Int32Rect(left, top,
            Math.Min(frame.PixelWidth, width - left), Math.Min(frame.PixelHeight, height - top));
        lastDisposal = Query(frame.Metadata, "/grctlext/Disposal", 0);
        if (lastDisposal == 3) backup = (byte[])pixels.Clone();

        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = frame.PixelWidth * 4;
        var data = new byte[stride * frame.PixelHeight];
        converted.CopyPixels(data, stride, 0);
        for (int y = 0; y < lastRect.Height; y++)
            for (int x = 0; x < lastRect.Width; x++)
            {
                int from = y * stride + x * 4;
                if (data[from + 3] == 0) continue; // 透明部分は下の絵を残す
                Buffer.BlockCopy(data, from, pixels, ((top + y) * width + left + x) * 4, 4);
            }
        Bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * 4, 0);

        // 単位は 1/100 秒。極端に短い指定は 0.1 秒にする
        int delay = Query(frame.Metadata, "/grctlext/Delay", 10);
        timer.Interval = TimeSpan.FromMilliseconds((delay <= 1 ? 10 : delay) * 10);
    }
}
