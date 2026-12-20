using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using DVDForge.App.Burning;
using DVDForge.Core;
using Microsoft.Win32;

namespace DVDForge.App;

public partial class MainWindow : Window
{
    static readonly string[] VideoExtensions =
    [
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".asf", ".flv", ".webm", ".mpg", ".mpeg", ".m2v", ".vob", ".ts", ".m2ts",
        ".mts", ".3gp", ".3g2", ".ogv", ".divx", ".xvid", ".rm", ".rmvb", ".dv", ".f4v", ".mxf",
    ];

    readonly Tools tools = Tools.Find();
    readonly ObservableCollection<VideoItem> items = [];
    readonly string cache = Path.Combine(Path.GetTempPath(), "DVDForge", "cache");
    // made before InitializeComponent: the title box's first TextChanged fires while the window is still loading
    readonly DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    readonly List<Task> pending = [];
    CancellationTokenSource? job;
    DiscState? discState;
    int previewPage = 1, previewVersion;
    Task previewTask = Task.CompletedTask;
    Task drivesTask = Task.CompletedTask;
    int probing;

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(cache);
        List.ItemsSource = items;
        items.CollectionChanged += OnItemsChanged;
        previewTimer.Tick += (_, _) => { previewTimer.Stop(); previewTask = RenderPreviewAsync(); };
        TaskbarItemInfo = new TaskbarItemInfo();
        ((FrameworkElement)FillBar.Parent).SizeChanged += (_, _) => UpdatePlan();

        var missing = tools.Missing();
        if (missing.Count > 0)
        {
            ToolsWarning.Visibility = Visibility.Visible;
            ToolsWarningText.Text = $"Can't find {string.Join(", ", missing)}. Reinstall DVDForge, or put them in the \"tools\" folder beside DVDForge.exe.";
        }
        Loaded += (_, _) => drivesTask = RefreshDrivesAsync();
        Closing += OnClosing;
        UpdatePlan();
    }

    DiscSize Size => Dual.IsChecked == true ? DiscSize.DualLayer : DiscSize.SingleLayer;
    string Title_ => string.IsNullOrWhiteSpace(DiscTitle.Text) ? "My DVD" : DiscTitle.Text.Trim();

    // ---------- adding videos ----------

    /// <summary>Adds files (and the videos inside any folders), reading each with ffprobe.</summary>
    public async Task AddFilesAsync(IEnumerable<string> paths)
    {
        var files = new List<string>();
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
                files.AddRange(Directory.EnumerateFiles(p).Where(f => VideoExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
                    .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase));
            else if (File.Exists(p)) files.Add(p);
        }
        files = files.Where(f => !items.Any(i => string.Equals(i.Media.Path, f, StringComparison.OrdinalIgnoreCase))).ToList();
        if (files.Count == 0) return;

        probing += files.Count;
        ShowProbing();
        var failed = new List<string>();
        using var gate = new SemaphoreSlim(3);
        var reads = files.Select(async f =>
        {
            await gate.WaitAsync();
            try { return (f, info: await Probe.RunAsync(tools, f)); }
            catch (Exception) { return (f, info: (MediaInfo?)null); }
            finally { gate.Release(); }
        }).ToList();

        // keep the order they were given in, whatever order ffprobe finishes
        foreach (var r in reads)
        {
            var (f, info) = await r;
            probing--;
            ShowProbing();
            if (info is null || (!info.HasVideo && !info.HasAudio) || info.Duration <= TimeSpan.Zero)
            {
                failed.Add(Path.GetFileName(f));
                continue;
            }
            if (items.Count >= 99) { failed.Add(Path.GetFileName(f) + " (a DVD holds 99 videos at most)"); continue; }
            var item = new VideoItem(info);
            item.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(VideoItem.Name)) SchedulePreview(); };
            items.Add(item);
            var t = LoadThumbAsync(item);
            pending.Add(t);
        }
        if (failed.Count > 0)
            MessageBox.Show(this, "These couldn't be read as videos:\n\n" + string.Join("\n", failed.Take(15)) + (failed.Count > 15 ? "\n…" : ""),
                "DVDForge", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    void ShowProbing()
    {
        Probing.Visibility = probing > 0 ? Visibility.Visible : Visibility.Collapsed;
        ProbingText.Text = probing == 1 ? "Reading 1 video…" : $"Reading {probing} videos…";
    }

    async Task LoadThumbAsync(VideoItem item)
    {
        if (!item.Media.HasVideo) return;
        var fi = new FileInfo(item.Media.Path);
        string key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}")))[..16];
        string png = Path.Combine(cache, key + ".png");
        try
        {
            if (!File.Exists(png)) await Encoder.ThumbnailAsync(tools, item.Media, png, CancellationToken.None);
            if (!File.Exists(png)) return;
            item.ThumbPath = png;
            item.Thumb = LoadImage(png);
            SchedulePreview();
        }
        catch (Exception) { /* no picture: the card shows its number instead */ }
    }

    static BitmapImage LoadImage(string path)
    {
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = new MemoryStream(File.ReadAllBytes(path));
        img.EndInit();
        img.Freeze();
        return img;
    }

    void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        for (int i = 0; i < items.Count; i++) items[i].Number = i + 1;
        bool any = items.Count > 0;
        List.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        ListSummary.Text = any
            ? $"{items.Count} {(items.Count == 1 ? "video" : "videos")} · {Planner.Length(TimeSpan.FromTicks(items.Sum(i => i.Media.Duration.Ticks)))} · they play in this order. Click a name to change it."
            : "They play in this order. Click a name to change it.";
        int pages = Planner.MenuPages(items.Count);
        if (previewPage > pages) previewPage = pages;
        UpdatePlan();
        SchedulePreview();
    }

    void OnAdd(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add videos",
            Multiselect = true,
            Filter = "Videos|" + string.Join(';', VideoExtensions.Select(x => "*" + x)) + "|All files|*.*",
        };
        if (dlg.ShowDialog(this) == true) _ = AddFilesAsync(dlg.FileNames);
    }

    void OnEmptyClick(object sender, MouseButtonEventArgs e) => OnAdd(sender, e);

    void OnDragOver(object sender, DragEventArgs e)
    {
        bool files = e.Data.GetDataPresent(DataFormats.FileDrop) && job is null;
        e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
        DropOverlay.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    void OnDragLeave(object sender, DragEventArgs e) => DropOverlay.Visibility = Visibility.Collapsed;

    void OnDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (job is null && e.Data.GetData(DataFormats.FileDrop) is string[] paths) _ = AddFilesAsync(paths);
    }

    static VideoItem? ItemOf(object sender) => (sender as FrameworkElement)?.DataContext as VideoItem;

    void Move(VideoItem? item, int by)
    {
        if (item is null) return;
        int i = items.IndexOf(item), j = i + by;
        if (i < 0 || j < 0 || j >= items.Count) return;
        items.Move(i, j);
        List.SelectedItem = item;
    }

    void OnUp(object sender, RoutedEventArgs e) => Move(ItemOf(sender), -1);
    void OnDown(object sender, RoutedEventArgs e) => Move(ItemOf(sender), +1);
    void OnRemove(object sender, RoutedEventArgs e) { if (ItemOf(sender) is { } i) items.Remove(i); }

    void OnListKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        if (List.SelectedItem is not VideoItem item) return;
        if (e.Key == Key.Delete) { items.Remove(item); e.Handled = true; }
        else if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.Alt) { Move(item, -1); e.Handled = true; }
        else if (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt) { Move(item, +1); e.Handled = true; }
    }

    // ---------- the plan: how full, how good ----------

    void OnSize(object sender, RoutedEventArgs e) { if (IsLoaded) UpdatePlan(); }
    void OnTitleChanged(object sender, TextChangedEventArgs e) => SchedulePreview();

    DiscPlan Plan() => Planner.Plan(items.Select(i => i.Media).ToList(), Size);

    void UpdatePlan()
    {
        if (QualityText is null) return;
        var plan = Plan();
        double track = ((FrameworkElement)FillBar.Parent).ActualWidth;
        if (items.Count == 0)
        {
            FillText.Text = $"Holds about {Planner.Length(plan.GoodQualityCapacity)} at good quality";
            QualityText.Text = "";
            QualityHint.Text = "";
            FillBar.Width = 0;
        }
        else
        {
            var brush = (Brush)FindResource(plan.Quality switch
            {
                Quality.Excellent or Quality.VeryGood => "Mint",
                Quality.Good => "Sky",
                Quality.Okay => "Sun",
                _ => "Coral",
            });
            FillBar.Background = brush;
            QualityText.Foreground = brush;
            FillBar.Width = Math.Max(14, track * Math.Min(1, plan.FillFraction));
            FillText.Text = $"{Planner.Length(plan.TotalLength)} of video · about {plan.EstimatedBytes / 1e9:0.0} of {plan.CapacityBytes / 1e9:0.0} GB";
            QualityText.Text = Planner.Describe(plan.Quality);
            string hint = plan.Quality switch
            {
                Quality.Excellent => "As good as DVD gets.",
                Quality.VeryGood => "Hard to tell from the original on a TV.",
                Quality.Good => "Looks good on a TV.",
                Quality.Okay => "Fine for cartoons; fast action may look a little soft.",
                Quality.Low => "Fast scenes will look blocky. Fewer videos per disc would look better.",
                _ => "Take some videos off to fit.",
            };
            if (Size == DiscSize.SingleLayer && plan.Quality is Quality.TooLong or Quality.Low or Quality.Okay)
            {
                var dual = Planner.Plan(items.Select(i => i.Media).ToList(), DiscSize.DualLayer);
                if (dual.Fits) hint += $" A dual-layer disc would give {QualityWords(dual.Quality)}.";
            }
            QualityHint.Text = hint;
        }
        bool canMake = items.Count > 0 && plan.Fits && job is null;
        IsoButton.IsEnabled = FolderButton.IsEnabled = canMake;
        BurnButton.IsEnabled = canMake && Drives.SelectedItem is Drive;
    }

    static string QualityWords(Quality q) => q switch
    {
        Quality.Excellent => "the best quality",
        Quality.VeryGood => "very good quality",
        Quality.Good => "good quality",
        Quality.Okay => "okay quality",
        Quality.Low => "low quality",
        _ => "too long",
    };

    // ---------- menu preview ----------

    void SchedulePreview()
    {
        previewTimer.Stop();
        previewTimer.Start();
    }

    async Task RenderPreviewAsync()
    {
        int version = ++previewVersion;
        if (items.Count == 0)
        {
            Preview.Source = null;
            PreviewEmpty.Visibility = Visibility.Visible;
            PageArrows.Visibility = Visibility.Collapsed;
            return;
        }
        var pages = MenuLayout.Pages(items.Count);
        previewPage = Math.Clamp(previewPage, 1, pages.Count);
        var page = pages[previewPage - 1];
        string title = Title_;
        var names = items.Select(i => string.IsNullOrWhiteSpace(i.Name) ? VideoItem.CleanName(i.Media.Path) : i.Name.Trim()).ToList();
        var lengths = items.Select(i => i.Media.Duration).ToList();
        var thumbs = items.Select(i => i.ThumbPath).ToList();
        string png = Path.Combine(cache, $"preview-{version % 4}.png");
        try
        {
            await Task.Run(() => MenuRenderer.Background(page, title, names, lengths, thumbs, png));
        }
        catch (Exception)
        {
            return;
        }
        if (version != previewVersion) return;
        Preview.Source = LoadImage(png);
        PreviewEmpty.Visibility = Visibility.Collapsed;
        PageArrows.Visibility = pages.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageText.Text = $"Page {previewPage} of {pages.Count}";
    }

    void OnPrevPage(object sender, RoutedEventArgs e) { previewPage = Math.Max(1, previewPage - 1); SchedulePreview(); }
    void OnNextPage(object sender, RoutedEventArgs e) { previewPage = Math.Min(Planner.MenuPages(items.Count), previewPage + 1); SchedulePreview(); }

    // ---------- drives ----------

    void OnRefreshDrives(object sender, RoutedEventArgs e) => drivesTask = RefreshDrivesAsync();

    async Task RefreshDrivesAsync()
    {
        DriveStatus.Text = "Looking for DVD burners…";
        IReadOnlyList<Drive> found;
        try { found = await DiscBurner.DrivesAsync(); }
        catch (Exception)
        {
            found = [];
        }
        var keep = (Drives.SelectedItem as Drive)?.Id;
        Drives.ItemsSource = found;
        Drives.SelectedItem = found.FirstOrDefault(d => d.Id == keep) ?? found.FirstOrDefault();
        if (found.Count == 0)
        {
            discState = null;
            DriveStatus.Text = "No DVD burner found. You can still save an ISO or a VIDEO_TS folder.";
        }
        UpdatePlan();
    }

    async void OnDriveChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdatePlan();
        if (Drives.SelectedItem is not Drive d) return;
        DriveStatus.Text = "Checking the disc…";
        try { discState = await DiscBurner.CheckAsync(d); }
        catch (Exception ex) { discState = new DiscState(false, false, 0, "Couldn't check the drive: " + ex.Message); }
        if (ReferenceEquals(Drives.SelectedItem, d)) DriveStatus.Text = discState.Message;
    }

    // ---------- making the disc ----------

    bool CheckReady()
    {
        if (items.Count == 0) return false;
        if (tools.Missing().Count > 0)
        {
            MessageBox.Show(this, ToolsWarningText.Text, "DVDForge", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        var plan = Plan();
        if (!plan.Fits)
        {
            MessageBox.Show(this, "That's too much video for this disc. Take some videos off" +
                (Size == DiscSize.SingleLayer ? ", or pick a dual-layer disc." : "."), "DVDForge", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        return true;
    }

    async void OnBurn(object sender, RoutedEventArgs e)
    {
        if (!CheckReady() || Drives.SelectedItem is not Drive drive) return;
        var check = await CheckDiscAsync(drive, ask: false);
        if (check is null) return;
        string title = Title_; // read the window on the UI thread only

        await RunJobAsync("Burning your DVD", 0.82, async (disc, work, ct, report) =>
        {
            string iso = Path.Combine(work, "disc.iso");
            await Task.Run(() => DvdImage.Write(disc, iso, title, new Progress<double>(f => report(f * 0.1, "Making the disc image", "")), ct), ct);

            // The disc may have been swapped during an hour of converting: look again, and ask if it's not right.
            if (await CheckDiscAsync(drive, ask: true) is null)
            {
                await KeepIsoAsync(iso, title, "Save the DVD as an ISO instead?", null);
                return;
            }
            try
            {
                await DiscBurner.BurnAsync(drive, iso, new Progress<(double Fraction, string Detail)>(p => report(0.1 + p.Fraction * 0.9, "Burning", p.Detail)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Don't throw away all that converting: offer the finished DVD as an ISO to burn again later.
                await KeepIsoAsync(iso, title, "Burning didn't work — save the DVD as an ISO?", ex.Message);
                return;
            }
            Done("Your DVD is ready! It's been ejected — pop it in any DVD player.");
        });
    }

    /// <summary>Offers to keep a finished disc image after burning was skipped or failed.</summary>
    async Task KeepIsoAsync(string iso, string title, string dialogTitle, string? problem)
    {
        if (problem != null &&
            MessageBox.Show(this, $"Burning didn't work:\n\n{problem}\n\nYour DVD is converted and ready, though. Save it as an ISO so you can burn it again without converting?",
                "DVDForge", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            throw new OperationCanceledException();
        var save = new SaveFileDialog { Title = dialogTitle, FileName = SafeFile(title) + ".iso", Filter = "Disc image|*.iso" };
        if (save.ShowDialog(this) != true) throw new OperationCanceledException();
        BusyStep.Text = "Saving the ISO";
        BusyDetail.Text = Path.GetFileName(save.FileName);
        string to = save.FileName;
        await Task.Run(() =>
        {
            if (File.Exists(to)) File.Delete(to);
            if (string.Equals(Path.GetPathRoot(Path.GetFullPath(iso)), Path.GetPathRoot(Path.GetFullPath(to)), StringComparison.OrdinalIgnoreCase))
                File.Move(iso, to);
            else
                File.Copy(iso, to);
        });
        Done($"Saved {Path.GetFileName(to)}. Burn it later with Windows (right-click → Burn disc image), or play it in VLC.");
    }

    /// <summary>Makes sure there's a blank DVD big enough. Returns null if there isn't (after telling them).</summary>
    async Task<DiscState?> CheckDiscAsync(Drive drive, bool ask)
    {
        while (true)
        {
            DiscState state;
            try { state = await DiscBurner.CheckAsync(drive); }
            catch (Exception ex) { state = new DiscState(false, false, 0, "Couldn't check the drive: " + ex.Message); }
            DriveStatus.Text = state.Message;
            string? problem = !state.Ready ? state.Message
                : Size == DiscSize.DualLayer && !state.DualLayer ? "This DVD needs a dual-layer disc (DVD+R DL), but that's a single-layer one."
                : state.FreeBytes > 0 && Plan().EstimatedBytes > state.FreeBytes ? "That disc is too small for this DVD."
                : null;
            if (problem is null) return state;
            if (!ask)
            {
                if (MessageBox.Show(this, problem + "\n\nStart converting anyway? You can put the disc in before it's done.", "DVDForge",
                        MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                    return state;
                return null;
            }
            if (MessageBox.Show(this, problem + "\n\nPut a blank DVD in the drive, then click OK.\nCancel keeps your DVD as an ISO file instead.",
                    "DVDForge", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
                return null;
        }
    }

    async void OnSaveIso(object sender, RoutedEventArgs e)
    {
        if (!CheckReady()) return;
        var dlg = new SaveFileDialog { Title = "Save the DVD as an ISO", FileName = SafeFile(Title_) + ".iso", Filter = "Disc image|*.iso" };
        if (dlg.ShowDialog(this) != true) return;
        await SaveIsoAsync(dlg.FileName);
    }

    internal async Task SaveIsoAsync(string path)
    {
        string title = Title_; // read the window on the UI thread only
        await RunJobAsync("Making your ISO", 0.95, async (disc, work, ct, report) =>
        {
            await Task.Run(() => DvdImage.Write(disc, path, title, new Progress<double>(f => report(f, "Saving the ISO", Path.GetFileName(path))), ct), ct);
            Done($"Saved {Path.GetFileName(path)}.\n\nBurn it with Windows (right-click → Burn disc image), or play it in VLC.");
        });
    }

    async void OnSaveFolder(object sender, RoutedEventArgs e)
    {
        if (!CheckReady()) return;
        var dlg = new OpenFolderDialog { Title = "Where should the VIDEO_TS folder go?" };
        if (dlg.ShowDialog(this) != true) return;
        string dest = dlg.FolderName;
        if (Directory.Exists(Path.Combine(dest, "VIDEO_TS")) &&
            MessageBox.Show(this, "There's already a VIDEO_TS folder there. Replace it?", "DVDForge", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
            return;
        await RunJobAsync("Making your DVD folder", 0.97, async (disc, work, ct, report) =>
        {
            await Task.Run(() =>
            {
                foreach (var sub in new[] { "VIDEO_TS", "AUDIO_TS" })
                {
                    string to = Path.Combine(dest, sub);
                    if (Directory.Exists(to)) Directory.Delete(to, true);
                    Directory.CreateDirectory(to);
                    var files = Directory.GetFiles(Path.Combine(disc, sub));
                    for (int i = 0; i < files.Length; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        string target = Path.Combine(to, Path.GetFileName(files[i]));
                        if (string.Equals(Path.GetPathRoot(files[i]), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
                            File.Move(files[i], target);
                        else
                            File.Copy(files[i], target);
                        report((i + 1.0) / Math.Max(1, files.Length), "Saving the folder", Path.GetFileName(files[i]));
                    }
                }
            }, ct);
            Done($"Saved VIDEO_TS in {dest}.");
        });
    }

    delegate void Report(double fraction, string step, string detail);

    /// <summary>Builds the disc, then hands its folder to <paramref name="finish"/>; shows progress, handles Stop, cleans up.</summary>
    async Task RunJobAsync(string title, double buildShare, Func<string, string, CancellationToken, Report, Task> finish)
    {
        job = new CancellationTokenSource();
        var ct = job.Token;
        string work = Path.Combine(Path.GetTempPath(), "DVDForge", "job-" + Guid.NewGuid().ToString("N")[..8]);
        var started = Stopwatch.StartNew();
        double last = 0;

        void Show(string step, string detail, double overall)
        {
            last = Math.Max(last, overall);
            BusyStep.Text = step;
            BusyDetail.Text = detail;
            BusyBar.Value = last;
            BusyPercent.Text = $"{last * 100:0}%";
            TaskbarItemInfo.ProgressValue = last;
            if (last > 0.03 && started.Elapsed.TotalSeconds > 20)
            {
                var left = TimeSpan.FromSeconds(started.Elapsed.TotalSeconds * (1 - last) / last);
                BusyEta.Text = left.TotalMinutes < 1 ? "less than a minute left" : $"about {Planner.Length(left)} left";
            }
        }

        BusyTitle.Text = title;
        BusyEta.Text = "";
        Show("Getting ready", "", 0);
        Busy.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Normal;
        UpdatePlan();
        KeepAwake(true);
        try
        {
            var discItems = items.Select(i => new DiscItem(i.Media, string.IsNullOrWhiteSpace(i.Name) ? VideoItem.CleanName(i.Media.Path) : i.Name.Trim())).ToList();
            var size = Size;
            string discTitle = Title_;
            var progress = new Progress<BuildProgress>(p => Show(p.Step, p.Detail, p.Overall * buildShare));
            string disc = await Task.Run(() => new DiscBuilder(tools).BuildAsync(discTitle, discItems, size, work, progress, ct), ct);
            await finish(disc, work, ct, (f, step, detail) => Dispatcher.Invoke(() => Show(step, detail, buildShare + Math.Clamp(f, 0, 1) * (1 - buildShare))));
        }
        catch (OperationCanceledException)
        {
            // stopped: nothing to say
        }
        catch (Exception ex)
        {
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Error;
            if (Quiet) { Notes.Add("ERROR " + ex); return; }
            MessageBox.Show(this, ex.Message, "DVDForge — that didn't work", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            KeepAwake(false);
            job.Dispose();
            job = null;
            Busy.Visibility = Visibility.Collapsed;
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
            UpdatePlan();
            _ = Task.Run(() => { try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch (Exception) { } });
        }
    }

    void Done(string message)
    {
        Busy.Visibility = Visibility.Collapsed;
        TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
        FlashWindow();
        if (Quiet) { Notes.Add("DONE " + message); return; }
        MessageBox.Show(this, message, "DVDForge — done", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    void OnCancel(object sender, RoutedEventArgs e)
    {
        if (job is null) return;
        if (BusyStep.Text == "Burning" &&
            MessageBox.Show(this, "Stopping now will ruin the disc. Stop anyway?", "DVDForge", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        CancelButton.IsEnabled = false;
        BusyStep.Text = "Stopping…";
        BusyDetail.Text = "";
        job.Cancel();
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        if (job is null) return;
        if (MessageBox.Show(this, "Your DVD isn't finished. Stop and close?", "DVDForge", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        job.Cancel();
    }

    void OnAbout(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        $"DVDForge {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}\n\n" +
        "Turns any videos into a DVD with a menu that plays in home DVD players (NTSC).\n\n" +
        "Uses FFmpeg (ffmpeg.org) to convert videos and dvdauthor / spumux (dvdauthor.sourceforge.net) to put the disc together, " +
        "both under the GNU GPL; their licences and source links are in the \"licenses\" folder beside DVDForge.exe. " +
        "Burning uses Windows' own disc engine.\n\nhttps://github.com/ReelForge-stream/DVDForge",
        "About DVDForge", MessageBoxButton.OK, MessageBoxImage.Information);

    static string SafeFile(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, ' ');
        return s.Trim().Length == 0 ? "My DVD" : s.Trim();
    }

    // ---------- Windows bits: stay awake while working, flash when done ----------

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    [DllImport("user32.dll")]
    static extern bool FlashWindowEx(ref FLASHWINFO info);

    [StructLayout(LayoutKind.Sequential)]
    struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags, uCount, dwTimeout; }

    static void KeepAwake(bool on)
    {
        const uint Continuous = 0x80000000, System = 0x00000001;
        try { SetThreadExecutionState(on ? Continuous | System : Continuous); } catch (Exception) { }
    }

    void FlashWindow()
    {
        if (IsActive) return;
        try
        {
            var info = new FLASHWINFO { hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle, dwFlags = 3 | 12, uCount = 5 };
            info.cbSize = (uint)Marshal.SizeOf(info);
            FlashWindowEx(ref info);
        }
        catch (Exception) { }
    }

    // ---------- for the smoke test ----------

    /// <summary>Smoke test: no message boxes; what they'd have said goes in <see cref="Notes"/>.</summary>
    internal bool Quiet { get; set; }
    internal List<string> Notes { get; } = [];

    internal async Task SmokeSettleAsync()
    {
        var all = Task.WhenAll(pending.Append(drivesTask));
        await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(60)));
        previewTimer.Stop();
        previewTask = RenderPreviewAsync();
        await Task.WhenAny(previewTask, Task.Delay(TimeSpan.FromSeconds(30)));
    }

    internal string SmokeReport()
    {
        var plan = Plan();
        return string.Join("\n", [
            "OK",
            $"tools missing: {string.Join(",", tools.Missing())}",
            $"videos: {items.Count}",
            $"names: {string.Join(" | ", items.Select(i => i.Name))}",
            $"thumbs: {items.Count(i => i.Thumb != null)}",
            $"plan: {plan.Size} {Planner.Length(plan.TotalLength)} {plan.VideoKbps} kbps {plan.Quality}",
            $"preview: {(Preview.Source != null ? "drawn" : "none")}",
            $"drives: {(Drives.ItemsSource as IReadOnlyList<Drive>)?.Count ?? 0} — {DriveStatus.Text}",
            .. Notes]);
    }
}
