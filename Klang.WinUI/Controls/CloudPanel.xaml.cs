using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Klang_WinUI.Models;
using Klang_WinUI.Services;
using Klang_WinUI.Services.Cloud;

namespace Klang_WinUI.Controls;

/// <summary>“云端”首页列表中的一个歌单。</summary>
public sealed class CloudEntry
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string PlaylistId { get; init; } = "";
    /// <summary>歌单封面（没有时为 null，显示图标）。</summary>
    public Microsoft.UI.Xaml.Media.ImageSource? Cover { get; init; }
}

/// <summary>云端面板：扫码 / Cookie 登录、每日推荐、我的歌单、搜索结果。显示的是 <see cref="CloudSources.Current"/>。</summary>
public sealed partial class CloudPanel : UserControl
{
    private readonly ObservableCollection<CloudEntry> _entries = new();
    private readonly BulkObservableCollection<TrackItem> _tracks = new();
    private readonly DispatcherQueueTimer _qrTimer;
    private string _qrKey = "";
    private bool _qrBusy;
    private bool _active;
    private int _requestSeq;
    private bool _inTracksMode;

    /// <summary>点了“私人 FM”。</summary>
    public event Action<ICloudSource>? FmRequested;

    /// <summary>用户点播：参数为点播时的整个列表（作为播放队列）和被点的曲目。</summary>
    public event Action<List<TrackItem>, TrackItem>? TrackInvoked;

    private ICloudSource Svc => CloudSources.Current;

    public CloudPanel()
    {
        InitializeComponent();
        UiAnimations.AttachFade(LoginView);
        UiAnimations.AttachFade(HomeView);
        UiAnimations.AttachFade(TracksList);
        UiAnimations.AttachFade(BusyPanel, 6f);
        HomeList.ItemsSource = _entries;
        TracksList.ItemsSource = _tracks;

        _qrTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _qrTimer.Interval = TimeSpan.FromSeconds(2);
        _qrTimer.Tick += async (s, e) => await PollQrAsync();

        // 来源分段切换：每个来源一段；只有一个来源时不显示
        int col = 0;
        foreach (var src in CloudSources.All)
        {
            SourceSwitchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var seg = new Button { Content = src.DisplayName, Tag = src.Key };
            AutomationProperties.SetName(seg, src.DisplayName);
            Grid.SetColumn(seg, col++);
            seg.Click += (s, e) => SelectSource((string)((Button)s).Tag);
            SourceSwitchGrid.Children.Add(seg);
            var s = src;
            // 只有当前显示的来源变化才刷新界面；封面缓存不分来源，都要通知主窗口
            s.LoginChanged += () => DispatcherQueue.SafeEnqueue(() =>
            {
                if (!s.IsLoggedIn) CloudListCache.Clear(s.Key);   // 退出（或登录失效）后不该再看到这个账号的歌单
                if (s == Svc) UpdateView();
            });
            s.CoverCached += t => DispatcherQueue.SafeEnqueue(() => CoverReady?.Invoke(t));
        }
        ApplySourceUi();
        UpdateView();
        L.LanguageChanged += () => DispatcherQueue.SafeEnqueue(() => { ApplyTiles(); BuildAccountMenu(); });
    }

    /// <summary>分段切换的样式：当前来源那一段凸起。</summary>
    private void UpdateSourceSegments()
    {
        var on = (Style)Resources["SegmentOnStyle"];
        var off = (Style)Resources["SegmentOffStyle"];
        foreach (var seg in SourceSwitchGrid.Children.OfType<Button>())
            seg.Style = (string)seg.Tag == Svc.Key ? on : off;
    }

    // 头像和它的菜单在侧栏的标题行里，由 NavigationPane 交过来
    private PersonPicture? _avatar;
    private MenuFlyout? _accountMenu;
    private MenuFlyoutSubItem? _qualityMenu;

    public void AttachAccount(PersonPicture avatar, MenuFlyout menu)
    {
        _avatar = avatar;
        _accountMenu = menu;
        UpdateView();
    }

    public bool IsLoggedIn => Svc.IsLoggedIn;

    /// <summary>打开着的列表（歌单 / 每日推荐 / 搜索结果）的标题；在首页时为 null。</summary>
    public string? OpenTitle { get; private set; }

    /// <summary>标题、登录状态变了，侧栏的标题行要跟着更新。</summary>
    public event Action? HeaderChanged;

    /// <summary>重建头像的菜单：昵称 + 音质（单选）+ 退出登录。</summary>
    private void BuildAccountMenu()
    {
        if (_accountMenu is not { } menu) return;
        var src = Svc;
        menu.Items.Clear();
        menu.Items.Add(new MenuFlyoutItem { Text = src.Nickname, IsEnabled = false });
        menu.Items.Add(new MenuFlyoutSeparator());
        var quality = _qualityMenu = new MenuFlyoutSubItem();
        ToolTipService.SetToolTip(quality, L.T("播放音质（不可用时自动降级）"));
        foreach (var (key, label) in src.Qualities)
        {
            var item = new RadioMenuFlyoutItem { Text = label, Tag = key, GroupName = "CloudQuality", IsChecked = key == src.PreferredQuality };
            item.Click += (s, e) =>
            {
                Svc.PreferredQuality = (string)((MenuFlyoutItem)s).Tag;
                UpdateQualityText();
            };
            quality.Items.Add(item);
        }
        menu.Items.Add(quality);
        UpdateQualityText();
        var logout = new MenuFlyoutItem { Text = L.T("退出登录…"), Icon = new FontIcon { Glyph = "" } };
        logout.Click += Logout_Click;
        menu.Items.Add(logout);
    }

    private void UpdateQualityText()
    {
        var src = Svc;
        string label = src.Qualities.FirstOrDefault(q => q.Key == src.PreferredQuality).Label ?? "";
        if (_qualityMenu != null) _qualityMenu.Text = label.Length > 0 ? L.T("音质") + " · " + label : L.T("音质");
    }

    /// <summary>按当前来源刷新登录提示、音质列表等。</summary>
    private void ApplySourceUi()
    {
        var src = Svc;
        LoginTitleText.Text = L.F("登录{0}", src.DisplayName);

        _loadingQrMode = true;
        QrModeBox.Items.Clear();
        foreach (var (key, label) in src.QrModes)
            QrModeBox.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        _qrMode = src.QrModes[0].Key;
        QrModeBox.SelectedIndex = 0;
        QrModeBox.Visibility = src.QrModes.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        _loadingQrMode = false;

        QrStatusText.Text = src.QrHintFor(_qrMode);
        CookieExpander.Visibility = src.SupportsCookieLogin ? Visibility.Visible : Visibility.Collapsed;
        CookieBox.PlaceholderText = src.CookieHint;
        CookieBox.Password = "";
        CookieStatusText.Text = "";

        UpdateSourceSegments();
        ApplyTiles();
    }

    /// <summary>每日推荐 / 私人 FM：平台支持哪个就显示哪个，只有一个时占满一行。</summary>
    private void ApplyTiles()
    {
        bool daily = Svc.HasDailyRecommend, fm = Svc.HasPersonalFm;
        DailyTile.Visibility = daily ? Visibility.Visible : Visibility.Collapsed;
        FmTile.Visibility = fm ? Visibility.Visible : Visibility.Collapsed;
        TilesGrid.Visibility = daily || fm ? Visibility.Visible : Visibility.Collapsed;
        // 列表头里的文字不等自动翻译，直接设好；名字太长被截断时看提示
        if (daily) DailyTileText.Text = Svc.DailyRecommendTitle;
        ToolTipService.SetToolTip(DailyTile, daily ? Svc.DailyRecommendTitle : null);
        FmTileText.Text = L.T("私人 FM");
        ToolTipService.SetToolTip(FmTile, L.T("一首接一首的推荐"));
        MyPlaylistsText.Text = L.T("我的歌单");
        TilesGrid.ColumnDefinitions.Clear();
        for (int i = 0; i < (daily && fm ? 2 : 1); i++)
            TilesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(FmTile, daily && fm ? 1 : 0);
    }

    private string _qrMode = "";
    private bool _loadingQrMode;

    private async void QrModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingQrMode || QrModeBox.SelectedItem is not ComboBoxItem it || it.Tag is not string key || key == _qrMode) return;
        _qrMode = key;
        _qrTimer.Stop();
        _qrKey = "";
        QrImage.Source = null;
        QrStatusText.Text = Svc.QrHintFor(_qrMode);
        if (_active) await RefreshQrAsync();
    }

    private void SelectSource(string key)
    {
        if (key == Svc.Key) return;
        var src = CloudSources.Get(key);
        if (src == null) return;
        CloudSources.Current = src;
        // 换了平台：丢掉上一个平台的二维码、歌单和列表
        _requestSeq++;
        _qrTimer.Stop();
        _qrKey = "";
        QrImage.Source = null;
        _entries.Clear();
        _homeLoaded = false;
        _tracks.Clear();
        _inTracksMode = false;
        HideBusy();
        ApplySourceUi();
        UpdateView();
        if (_active && !Svc.IsLoggedIn) _ = RefreshQrAsync();
    }

    /// <summary>云端曲目的封面缓存完成，供主窗口刷新封面。</summary>
    public event Action<TrackItem>? CoverReady;

    #region 显示 / 隐藏

    public void OnShown()
    {
        _active = true;
        UpdateView();
        if (!Svc.IsLoggedIn && !_inTracksMode)
        {
            if (_qrKey.Length == 0) _ = RefreshQrAsync();
            else _qrTimer.Start();
        }
    }

    public void OnHidden()
    {
        _active = false;
        _qrTimer.Stop();
    }

    private void UpdateView()
    {
        bool logged = Svc.IsLoggedIn;
        SourceSwitch.Visibility = CloudSources.All.Count > 1 && !_inTracksMode ? Visibility.Visible : Visibility.Collapsed;
        LoginView.Visibility = (!logged && !_inTracksMode) ? Visibility.Visible : Visibility.Collapsed;
        HomeView.Visibility = (logged && !_inTracksMode) ? Visibility.Visible : Visibility.Collapsed;
        TracksList.Visibility = _inTracksMode ? Visibility.Visible : Visibility.Collapsed;
        if (!_inTracksMode) OpenTitle = null;

        if (logged)
        {
            _qrTimer.Stop();
            BuildAccountMenu();
            if (_avatar != null)
            {
                _avatar.DisplayName = Svc.Nickname;
                var avatar = Svc.AvatarUrl;
                _avatar.ProfilePicture = Svc.IsTrustedUrl(avatar) && Uri.TryCreate(avatar, UriKind.Absolute, out var u)
                    ? new BitmapImage(u) { DecodePixelWidth = 56 } : null;
            }
            if (!_inTracksMode && !_homeLoaded && !_homeLoading) _ = LoadHomeAsync();
        }
        else
        {
            _entries.Clear();
            _homeLoaded = false;
            if (_active && !_inTracksMode && _qrKey.Length == 0 && !_qrBusy) _ = RefreshQrAsync();
        }
        HeaderChanged?.Invoke();
    }

    #endregion

    #region 登录

    private async Task RefreshQrAsync()
    {
        if (_qrBusy) return;
        _qrBusy = true;
        _qrTimer.Stop();
        QrRing.IsActive = true;
        QrStatusText.Text = L.T("正在获取二维码…");
        try
        {
            var src = Svc;
            var mode = _qrMode;
            var (key, png) = await src.CreateQrAsync(mode);
            if (src != Svc || mode != _qrMode) return;   // 等待期间换了来源或扫码方式
            if (key.Length == 0)
            {
                _qrKey = "";
                QrImage.Source = null;
                QrStatusText.Text = L.T("获取二维码失败，请检查网络后点击“刷新二维码”");
                return;
            }
            _qrKey = key;
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            QrImage.Source = bmp;
            QrStatusText.Text = Svc.QrHintFor(_qrMode);
            if (_active) _qrTimer.Start();
        }
        catch (Exception ex)
        {
            QrStatusText.Text = L.T("获取二维码失败：") + ex.Message;
        }
        finally
        {
            _qrBusy = false;
            QrRing.IsActive = false;
        }
    }

    private async Task PollQrAsync()
    {
        if (_qrKey.Length == 0 || _qrBusy) return;
        _qrBusy = true;
        try
        {
            var src = Svc;
            var key = _qrKey;
            var (state, msg) = await src.PollQrAsync(key);
            if (src != Svc || key != _qrKey) return;   // 等待期间换了来源或刷新了二维码
            switch (state)
            {
                case QrLoginState.Waiting: QrStatusText.Text = L.T("等待扫码…"); break;
                case QrLoginState.Scanned: QrStatusText.Text = L.T("已扫码，请在手机上确认登录"); break;
                case QrLoginState.Expired:
                    _qrTimer.Stop();
                    _qrKey = "";
                    QrStatusText.Text = L.T("二维码已过期，正在刷新…");
                    _qrBusy = false;
                    await RefreshQrAsync();
                    return;
                case QrLoginState.Success:
                    _qrTimer.Stop();
                    _qrKey = "";
                    QrStatusText.Text = L.T("登录成功");
                    break;
                default:
                    QrStatusText.Text = L.T("登录出错：") + msg;
                    break;
            }
        }
        finally
        {
            _qrBusy = false;
        }
    }

    private async void RefreshQr_Click(object sender, RoutedEventArgs e)
    {
        _qrKey = "";
        await RefreshQrAsync();
    }

    private async void CookieLogin_Click(object sender, RoutedEventArgs e)
    {
        CookieLoginBtn.IsEnabled = false;
        CookieStatusText.Text = L.T("正在验证…");
        var (ok, msg) = await Svc.LoginWithCookieAsync(CookieBox.Password);
        CookieStatusText.Text = msg;
        CookieLoginBtn.IsEnabled = true;
        if (ok) CookieBox.Password = "";
    }

    /// <summary>退出登录：先确认（菜单里一点就退、要重新扫码，代价不小）。</summary>
    private async void Logout_Click(object sender, RoutedEventArgs e)
    {
        var src = Svc;
        var dlg = new ContentDialog
        {
            Style = Application.Current.Resources["DefaultContentDialogStyle"] as Style,
            RequestedTheme = ThemeService.Current,
            XamlRoot = XamlRoot,
            Title = L.F("退出{0}账号？", src.DisplayName),
            Content = L.T("退出后需要重新扫码登录。"),
            PrimaryButtonText = L.T("退出登录"),
            CloseButtonText = L.T("取消"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || src != Svc) return;
        src.Logout();
        _qrKey = "";
        _inTracksMode = false;
        UpdateView();
    }

    #endregion

    #region 首页 / 列表

    private bool _homeLoading, _homeLoaded;

    private async Task LoadHomeAsync()
    {
        _homeLoading = true;
        ShowBusy(L.T("正在加载歌单…"), spinning: true);
        try
        {
            var src = Svc;
            var playlists = await src.GetUserPlaylistsAsync();
            if (src != Svc) return;   // 加载期间换了来源
            _entries.Clear();
            foreach (var pl in playlists)
            {
                _entries.Add(new CloudEntry
                {
                    Title = pl.IsLiked ? L.T("我喜欢的音乐") : pl.Name,
                    Subtitle = pl.CountText,
                    Glyph = pl.IsLiked ? "" : "",
                    PlaylistId = pl.Id,
                    Cover = CoverImage(src, pl.CoverUrl),
                });
            }
            _homeLoaded = true;
            HideBusy();
            // 后台先把“我喜欢的音乐”拉好：最常打开的歌单，点开时就不用等
            if (playlists.FirstOrDefault(p => p.IsLiked) is { } liked)
                _ = FetchAsync(PlaylistKey(src, liked.Id), () => src.GetPlaylistTracksAsync(liked.Id)).ContinueWith(_ => { }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            ShowBusy(L.T("加载歌单失败：") + ex.Message);
        }
        finally
        {
            _homeLoading = false;
        }
    }

    /// <summary>歌单封面小图：只显示平台自己的图片地址，按显示大小解码。</summary>
    private static Microsoft.UI.Xaml.Media.ImageSource? CoverImage(ICloudSource src, string url)
    {
        if (string.IsNullOrEmpty(url) || !src.IsTrustedUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        return new BitmapImage { UriSource = uri, DecodePixelWidth = 80, DecodePixelType = DecodePixelType.Logical };
    }

    private async void HomeList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not CloudEntry entry) return;
        var src = Svc;
        await ShowTracksAsync(entry.Title, () => src.GetPlaylistTracksAsync(entry.PlaylistId), PlaylistKey(src, entry.PlaylistId));
    }

    private async void DailyTile_Click(object sender, RoutedEventArgs e)
    {
        var src = Svc;
        // 每日推荐按天缓存（第二天就是另一份）
        await ShowTracksAsync(src.DailyRecommendTitle, src.GetDailyRecommendAsync, $"{src.Key}_daily_{DateTime.Now:yyyyMMdd}");
    }

    /// <summary>私人 FM 直接开始播放，不打开列表。</summary>
    private void FmTile_Click(object sender, RoutedEventArgs e) => FmRequested?.Invoke(Svc);

    private static string PlaylistKey(ICloudSource src, string playlistId) => $"{src.Key}_pl_{playlistId}";

    // 正在取的列表：同一个歌单同时只发一次请求（后台预取还没回来时用户点开，就等同一个结果）
    private readonly Dictionary<string, Task<List<TrackItem>>> _inflight = new();

    /// <summary>取最新的列表，成功（有内容）后存进缓存。界面线程调用。</summary>
    private Task<List<TrackItem>> FetchAsync(string key, Func<Task<List<TrackItem>>> loader)
    {
        if (_inflight.TryGetValue(key, out var running)) return running;
        var task = FetchCoreAsync(key, loader);
        _inflight[key] = task;
        return task;
    }

    private async Task<List<TrackItem>> FetchCoreAsync(string key, Func<Task<List<TrackItem>>> loader)
    {
        try
        {
            var list = await loader();
            if (list.Count > 0) CloudListCache.Save(key, list);
            return list;
        }
        finally { _inflight.Remove(key); }
    }

    /// <summary>搜索云端歌曲（由主搜索框回车触发）。</summary>
    public Task SearchAsync(string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return Task.CompletedTask;
        return ShowTracksAsync(L.F("搜索：{0}", keyword.Trim()), () => Svc.SearchAsync(keyword));
    }

    /// <summary>
    /// 打开一个列表。有缓存（cacheKey 不为空且打开过）时先显示缓存，再在后台取最新的，
    /// 歌或顺序变了才换上；取失败时保留缓存并提示。
    /// </summary>
    private async Task ShowTracksAsync(string title, Func<Task<List<TrackItem>>> loader, string? cacheKey = null)
    {
        int seq = ++_requestSeq;
        _inTracksMode = true;
        OpenTitle = title;
        var cached = cacheKey != null ? CloudListCache.Load(cacheKey) : null;
        if (cached != null)
        {
            _tracks.ReplaceAll(cached);
            MarkCurrent();
            UpdateView();
            HideBusy();
        }
        else
        {
            _tracks.Clear();
            UpdateView();
            ShowBusy(L.T("正在加载…"), spinning: true);
        }
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var list = cacheKey != null ? await FetchAsync(cacheKey, loader) : await loader();
            if (seq != _requestSeq) return; // 已被更新的请求取代
            bool changed = cached == null || !CloudListCache.SameTracks(cached, list);
            if (changed && (list.Count > 0 || cached == null)) { _tracks.ReplaceAll(list); MarkCurrent(); }
            CrashReporter.Note($"云端列表「{title}」：{list.Count} 首，{clock.ElapsedMilliseconds} ms" + (cached != null ? (changed ? "（先显示缓存，已更新）" : "（先显示缓存，没有变化）") : ""));
            if (_tracks.Count == 0) ShowBusy(L.T("无内容（可能未登录，或无搜索结果）"));
            else HideBusy();
        }
        catch (Exception ex)
        {
            App.LogError("Cloud list", $"{title}: {ex.GetType().Name}: {ex.Message}" + (ex.InnerException != null ? $" <- {ex.InnerException.GetType().Name}: {ex.InnerException.Message}" : ""));
            if (seq != _requestSeq) return;
            if (cached != null) ShowToast(L.T("更新失败，显示的是上次的内容"));
            else ShowBusy(L.T("加载失败：") + ex.Message);
        }
    }

    /// <summary>从打开的列表回到首页。</summary>
    public void GoBack()
    {
        _requestSeq++;
        _inTracksMode = false;
        HideBusy();
        UpdateView();
        if (!Svc.IsLoggedIn && _active && _qrKey.Length > 0) _qrTimer.Start();
    }

    private void TracksList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem t) TrackInvoked?.Invoke(_tracks.ToList(), t);
    }

    /// <summary>要求播放某首歌的 MV。</summary>
    public event Action<TrackItem>? MvRequested;

    /// <summary>要求把某首云端歌曲保存到曲库。</summary>
    public event Action<TrackItem>? SaveRequested;

    private DispatcherTimer? _toastTimer;

    /// <summary>在面板底部显示一条提示，几秒后自动消失（ms &lt;= 0 表示一直显示，直到下一条）。</summary>
    public void ShowToast(string text, int ms = 3500)
    {
        ToastText.Text = text;
        ToastBorder.Opacity = 1;
        _toastTimer?.Stop();
        if (ms <= 0) return;
        _toastTimer ??= new DispatcherTimer();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _toastTimer.Tick -= ToastTimer_Tick;
        _toastTimer.Tick += ToastTimer_Tick;
        _toastTimer.Start();
    }

    private void ToastTimer_Tick(object? sender, object e)
    {
        _toastTimer?.Stop();
        ToastBorder.Opacity = 0;
    }

    private void TrackRow_ContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: TrackItem t } fe) return;
        var flyout = BuildTrackMenu(t);
        if (args.TryGetPosition(fe, out var pt)) flyout.ShowAt(fe, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = pt });
        else flyout.ShowAt(fe);
        args.Handled = true;
    }

    private void TrackMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TrackItem t } btn) TrackRowHover.ShowMenu(btn, BuildTrackMenu(t));
    }

    private void TrackRow_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => TrackRowHover.Enter(sender, showMore: true);
    private void TrackRow_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => TrackRowHover.Exit(sender);
    private void TrackRow_PointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => TrackRowHover.Press(sender, e);
    private void TrackRow_PointerReleased(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e) => TrackRowHover.Release(sender);

    private void TrackThumb_ImageOpened(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement img) UiAnimations.FadeIn(img, 200);
    }

    private MenuFlyout BuildTrackMenu(TrackItem t)
    {
        var flyout = new MenuFlyout();
        var play = new MenuFlyoutItem { Text = L.T("播放"), Icon = new FontIcon { Glyph = "" } };
        play.Click += (s, e) => TrackInvoked?.Invoke(_tracks.ToList(), t);
        flyout.Items.Add(play);
        if (Svc.SupportsMv)
        {
            var mv = new MenuFlyoutItem { Text = L.T("播放 MV"), Icon = new FontIcon { Glyph = "" }, IsEnabled = t.MvId != "0" };
            if (!mv.IsEnabled) ToolTipService.SetToolTip(mv, L.T("这首歌没有 MV"));
            mv.Click += (s, e) => MvRequested?.Invoke(t);
            flyout.Items.Add(mv);
        }
        var save = new MenuFlyoutItem { Text = L.T("保存到曲库"), Icon = new FontIcon { Glyph = "" } };
        ToolTipService.SetToolTip(save, L.T("下载到设置里指定的文件夹（默认“音乐\\Klang”），写入标签、封面和歌词，之后不依赖缓存和会员也能播放"));
        save.Click += (s, e) => SaveRequested?.Invoke(t);
        flyout.Items.Add(save);
        return flyout;
    }

    /// <summary>高亮正在播放的云端曲目。</summary>
    public void SetCurrentTrack(TrackItem? track)
    {
        _current = track;
        MarkCurrent();
    }

    private TrackItem? _current;

    /// <summary>标出正在播放的那首。重新打开歌单时列表里是新的对象，所以按平台和歌曲 id 认，不按对象认。</summary>
    private void MarkCurrent()
    {
        TrackItem? hit = null;
        foreach (var t in _tracks)
        {
            bool same = ReferenceEquals(t, _current)
                || _current is { IsOnline: true } c && t.CloudId == c.CloudId && t.CloudSource == c.CloudSource;
            t.IsCurrent = same;
            if (same) hit ??= t;
        }
        TracksList.SelectedItem = hit;
    }

    private void ShowBusy(string text, bool spinning = false)
    {
        // 加载中且列表还是空的：显示骨架屏；列表里已有内容（刷新）时仍用转圈，避免盖住内容
        bool listEmpty = _inTracksMode ? _tracks.Count == 0 : _entries.Count == 0;
        if (spinning && listEmpty)
        {
            // 首页的列表上方还有两个入口和“我的歌单”标题，骨架屏往下让出位置
            Skeleton.Margin = new Thickness(0, _inTracksMode ? 0 : TilesGrid.Visibility == Visibility.Visible ? 82 : 22, 0, 0);
            Skeleton.Visibility = Visibility.Visible;
            BusyRing.IsActive = false;
            BusyPanel.Visibility = Visibility.Collapsed;
            return;
        }
        Skeleton.Visibility = Visibility.Collapsed;
        BusyText.Text = text;
        BusyRing.IsActive = spinning;
        BusyPanel.Visibility = Visibility.Visible;
    }

    private void HideBusy()
    {
        Skeleton.Visibility = Visibility.Collapsed;
        BusyRing.IsActive = false;
        BusyPanel.Visibility = Visibility.Collapsed;
    }

    #endregion
}
