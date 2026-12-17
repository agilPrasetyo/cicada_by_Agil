using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using static Cicada.Strings;

namespace Cicada.App;

sealed class NotesWindow : Window
{
    readonly Controller app;
    readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    ContentControl header = new(), bars = new(), live = new(), tabs = new(), footer = new();
    ScrollViewer scroll = new();
    string? builtFor;
    string tab = "notes";
    bool hiddenFromCapture;
    bool renderQueued, placedSubtitles, placing;
    bool autoScrollEnabled = true;
    DateTime autoScrollResumeAt = DateTime.MinValue;
    string? headerKey, tabsKey, barsKey;
    int lastGenerationId;
    readonly DispatcherTimer saveBoundsTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    readonly DispatcherTimer autoScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(35) };
    readonly TextBlock clockText = Ui.Text("", 13, Palette.Secondary, wrap: false), dueText = Ui.Text("", 12, Palette.Tertiary, wrap: false);

    public NotesWindow(Controller app)
    {
        this.app = app;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        FontFamily = Palette.Font;
        Title = L("知了");
        SourceInitialized += (_, _) =>
        {
            Native.MakeNonActivating(this);
            ApplyCaptureSetting();
        };
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) try { DragMove(); } catch { } };
        saveBoundsTimer.Tick += (_, _) =>
        {
            saveBoundsTimer.Stop();
            if (Subtitles || placing || !IsVisible) return;
            app.Settings.NotesLeft = Left;
            app.Settings.NotesTop = Top;
            app.Settings.NotesWidth = Width;
            app.Settings.NotesHeight = Height;
            app.Settings.Save();
        };
        LocationChanged += (_, _) => { if (!Subtitles && !placing && IsLoaded) { saveBoundsTimer.Stop(); saveBoundsTimer.Start(); } };
        autoScrollTimer.Tick += (_, _) =>
        {
            if (!IsVisible || Subtitles || !autoScrollEnabled || !app.Settings.InterviewHelper) return;
            if (tab is not ("interview" or "notes")) return;
            if (string.IsNullOrEmpty(app.Interview.AnswerEn) || DateTime.UtcNow < autoScrollResumeAt) return;
            if (scroll.ScrollableHeight <= 0 || scroll.VerticalOffset >= scroll.ScrollableHeight) return;
            scroll.ScrollToVerticalOffset(Math.Min(scroll.ScrollableHeight, scroll.VerticalOffset + 0.55));
        };
        clock.Tick += (_, _) => { Tick(); Pulse(); };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { clock.Start(); if (autoScrollEnabled) autoScrollTimer.Start(); }
            else { clock.Stop(); autoScrollTimer.Stop(); }
        };
        SizeChanged += (_, e) =>
        {
            if (!Subtitles) { if (!placing && IsLoaded) { saveBoundsTimer.Stop(); saveBoundsTimer.Start(); } return; }
            if (!e.HeightChanged) return;
            if (e.PreviousSize.Height <= 0 || !placedSubtitles) { Top = SystemParameters.WorkArea.Bottom - e.NewSize.Height - 16 + Ui.ShadowRoom; placedSubtitles = true; }
            else Top -= e.NewSize.Height - e.PreviousSize.Height;
        };
        Place();
        Render();
    }

    bool Subtitles => app.Settings.View == "subtitles";

    public void Place()
    {
        placing = true;
        try
        {
            var area = SystemParameters.WorkArea;
            if (Subtitles)
            {
                SizeToContent = SizeToContent.Height; MinHeight = 80; MinWidth = 480;
                Width = Math.Min(900, area.Width - 48) + 2 * Ui.ShadowRoom;
                Left = area.Left + (area.Width - Width) / 2; Top = area.Bottom - Math.Max(ActualHeight, MinHeight) - 16 + Ui.ShadowRoom;
                placedSubtitles = ActualHeight > 0;
            }
            else
            {
                SizeToContent = SizeToContent.Manual; MinHeight = 360; MinWidth = 340;
                if (app.Settings.NotesLeft is { } l && app.Settings.NotesTop is { } t
                    && app.Settings.NotesWidth is { } w && app.Settings.NotesHeight is { } h
                    && l + w > SystemParameters.VirtualScreenLeft + 40 && l < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 40
                    && t + h > SystemParameters.VirtualScreenTop + 40 && t < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40)
                {
                    Width = w; Height = h; Left = l; Top = t;
                }
                else if (app.Settings.NotesPosition == "center")
                {
                    Width = Math.Min(580, area.Width - 48) + 2 * Ui.ShadowRoom;
                    Height = Math.Min(460, area.Height - 48) + 2 * Ui.ShadowRoom;
                    Left = area.Left + (area.Width - Width) / 2;
                    Top = area.Top + 8 - Ui.ShadowRoom;
                }
                else
                {
                    Width = 400 + 2 * Ui.ShadowRoom; Height = Math.Min(820, area.Height - 32) + 2 * Ui.ShadowRoom;
                    Left = area.Right - Width - 16 + Ui.ShadowRoom; Top = area.Top + 16 - Ui.ShadowRoom;
                }
            }
        }
        finally
        {
            placing = false;
        }
    }

    void TogglePosition()
    {
        app.Settings.NotesPosition = app.Settings.NotesPosition == "center" ? "right" : "center";
        app.Settings.NotesLeft = null;
        app.Settings.NotesTop = null;
        app.Settings.NotesWidth = null;
        app.Settings.NotesHeight = null;
        app.Settings.Save();
        Place();
        headerKey = null;
        Render();
    }

    public void ApplyCaptureSetting()
    {
        var ok = Native.SetCaptureVisible(this, app.Settings.ShowInCapture);
        hiddenFromCapture = ok && !app.Settings.ShowInCapture;
        if (!ok && !app.Settings.ShowInCapture) Log.Debug("notes window: could not hide from capture, shown as visible");
        Render();
    }

    public void Refresh()
    {
        if (renderQueued) return;
        renderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => { renderQueued = false; Render(); });
    }

    void Collapse()
    {
        Hide();
        app.CollapsedWhileListening();
    }

    void Tick()
    {
        var session = app.Listen.SessionId is { } id ? app.Store.Get(id) : null;
        clockText.Text = app.Listen.Listening && session is not null ? Languages.Clock((DateTimeOffset.Now - session.StartedAt).TotalSeconds) : "";
        dueText.Text = Due() ?? "";
        if (app.Ending is { } p)
        {
            endingDetail.Text = LF("%lld 秒后结束会议并整理纪要", Controller.EndingLeft(p));
            endingNotice.Text = $"{app.EndingTitle(p)} · {LF("%lld 秒后结束", Controller.EndingLeft(p))}";
        }
    }

    ContentControl ending = new();
    string? endingKey;
    readonly TextBlock endingDetail = Ui.Text("", 12, Palette.Secondary);
    readonly TextBlock endingNotice = Ui.Text("", 13, Brushes.White, FontWeights.SemiBold, wrap: false);

    FrameworkElement EndingStrip()
    {
        if (!app.Listen.Listening) return new Border();
        if (app.ConfirmingEnd) return ConfirmEnd();
        if (app.Ending is not { } p)
        {
            return new Border();
        }
        Detach(endingDetail);
        var buttons = Ui.Row(8, Ui.Button(L("继续记录"), app.KeepRecording, Ui.Kind.Primary, height: 32),
                             Ui.Button(L("现在结束"), () => _ = app.StopListening(), height: 32));
        var stack = Ui.Stack(3, Ui.Text(app.EndingTitle(p), 14, Palette.Ink, FontWeights.Bold), endingDetail);
        buttons.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(buttons);
        Tick();
        return new Border { Background = Palette.AccentPale, CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Margin = new Thickness(12, 0, 12, 8), Child = stack };
    }

    FrameworkElement ConfirmEnd()
    {
        var stack = Ui.Stack(3, Ui.Text(L("结束这场会议？"), 14, Palette.Ink, FontWeights.Bold), Ui.Text(ConfirmEndDetail(), 12, Palette.Secondary));
        var buttons = Ui.Row(8, Ui.Button(L("继续记录"), app.CancelStop, height: 32),
                             Ui.Button(L("结束会议"), () => _ = app.StopListening(), Ui.Kind.Primary, height: 32));
        buttons.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(buttons);
        return new Border { Background = Palette.AccentPale, CornerRadius = new CornerRadius(12), Padding = new Thickness(14), Margin = new Thickness(12, 0, 12, 8), Child = stack };
    }

    string ConfirmEndDetail()
    {
        var s = app.Listen.SessionId is { } id ? app.Store.Get(id) : null;
        return LF("已记录 %@ · %lld 句。结束后停止收听，并整理一份完整版纪要。",
                  Languages.Clock(s is null ? 0 : (DateTimeOffset.Now - s.StartedAt).TotalSeconds), s?.Lines.Count ?? 0);
    }

    static void Detach(FrameworkElement e) { if (e.Parent is Panel p) p.Children.Remove(e); }

    void Render()
    {
        var mode = Subtitles ? "subtitles" : "notes";
        if (builtFor != mode)
        {
            builtFor = mode; headerKey = tabsKey = barsKey = null;
            header = new ContentControl(); bars = new ContentControl(); ending = new ContentControl(); endingKey = null; live = new ContentControl(); tabs = new ContentControl(); footer = new ContentControl();
            ask = new ContentControl(); toast = new ContentControl(); askKey = toastKey = null;
            scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(20, 16, 16, 12) };
            scroll.PreviewMouseWheel += (_, e) =>
            {
                e.Handled = true;
                autoScrollResumeAt = DateTime.UtcNow.AddSeconds(4);
                var next = Math.Clamp(scroll.VerticalOffset - e.Delta * 0.22, 0, scroll.ScrollableHeight);
                scroll.ScrollToVerticalOffset(next);
            };
            Content = Subtitles ? SubtitleFrame() : PanelFrame();
        }
        var key = $"{app.Listen.Listening}|{app.MicOn}|{app.Settings.ShowInCapture}|{hiddenFromCapture}";
        if (key != headerKey) { headerKey = key; header.Content = Header(); }
        Tick();
        if (Subtitles) { live.Content = SubtitleLine(); return; }
        var ek = !app.Listen.Listening ? null : app.ConfirmingEnd ? "confirm" : app.Ending is { } p ? p.Reason.ToString() : null;
        if (ek != endingKey) { endingKey = ek; ending.Content = EndingStrip(); }
        var bk = $"{app.Listen.Problem}|{app.Listen.ProblemStatus}|{(app.Listen.Listening && app.Notes.Status is NotesEngine.State.Failed or NotesEngine.State.RateLimited or NotesEngine.State.Unreachable or NotesEngine.State.Updating ? app.Notes.Status : null)}|{app.Ling.Health.Failure?.Why}|{app.Settings.AiProvider}|{app.CanSwitchToLing}|{app.Translator.GoogleOff && app.Translator.SentencesUntranslated}|{app.Settings.ShowInCapture}|{hiddenFromCapture}";
        if (bk != barsKey) { barsKey = bk; bars.Content = Bars(); }
        var asking = app.Listen.SessionId is { } aid && !app.Settings.ShowInCapture ? app.Fixes.Asking(aid) : null;
        var ak = asking is { } a0 ? $"{a0.Line.Id}|{a0.Fix}|{a0.Of}" : null;
        if (ak != askKey) { askKey = ak; ask.Content = AskCard(asking); }
        var tk = app.Fixes.Toast is { } t0 ? $"{t0.Id}|{app.Fixes.CanUndo}" : null;
        if (tk != toastKey) { toastKey = tk; toast.Content = FixViews.Toast(app.Fixes); }
        live.Content = LiveCard();
        var count = app.Listen.SessionId is { } sid ? app.Store.Get(sid)?.Lines.Count ?? 0 : 0;
        if ($"{tab}|{count}" != tabsKey) { tabsKey = $"{tab}|{count}"; tabs.Content = TabRow(); }
        footer.Content = Footer();
        var atBottom = scroll.VerticalOffset >= scroll.ScrollableHeight - 4;
        var offset = scroll.VerticalOffset;
        soundBars.Clear();
        scroll.Content = tab switch
        {
            "transcript" => Transcript(),
            "interview" => InterviewTabBody(),
            _ => NotesBody(),
        };
        var genId = app.Interview.GenerationId;
        var newGeneration = genId != lastGenerationId && !string.IsNullOrEmpty(app.Interview.Question);
        if (newGeneration)
        {
            lastGenerationId = genId;
            autoScrollResumeAt = DateTime.UtcNow.AddSeconds(2.5);
            if (autoScrollEnabled) autoScrollTimer.Start();
        }
        if (tab == "transcript" && atBottom) scroll.ScrollToEnd();
        else if (newGeneration && tab is "interview" or "notes") scroll.ScrollToTop();
        else scroll.ScrollToVerticalOffset(offset);
    }

    // MARK: The panel

    FrameworkElement PanelFrame()
    {
        var dock = new DockPanel();
        void Top(UIElement e) { DockPanel.SetDock(e, Dock.Top); dock.Children.Add(e); }
        Top(header);
        Top(ending);
        Top(bars);
        Top(ask);
        tabs.Margin = new Thickness(12, 0, 12, 0);
        Top(tabs);
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        live.Margin = new Thickness(12, 8, 12, 0);
        DockPanel.SetDock(live, Dock.Bottom);
        dock.Children.Add(live);
        toast.HorizontalAlignment = HorizontalAlignment.Center;
        toast.Margin = new Thickness(12, 8, 12, 0);
        DockPanel.SetDock(toast, Dock.Bottom);
        dock.Children.Add(toast);
        dock.Children.Add(scroll);
        var host = new Grid();
        host.Children.Add(Ui.Floating(dock, Palette.Surface));
        AddResizeHandles(host);
        return host;
    }

    void AddResizeHandles(Grid host)
    {
        double m = Ui.ShadowRoom;
        void Handle(HorizontalAlignment ha, VerticalAlignment va, double w, double h, Thickness margin, Cursor cursor, Action<double, double> onDrag)
        {
            var t = new System.Windows.Controls.Primitives.Thumb
            {
                HorizontalAlignment = ha,
                VerticalAlignment = va,
                Margin = margin,
                Cursor = cursor,
                Opacity = 0,
            };
            if (!double.IsNaN(w)) t.Width = w;
            if (!double.IsNaN(h)) t.Height = h;
            t.DragDelta += (_, e) => onDrag(e.HorizontalChange, e.VerticalChange);
            host.Children.Add(t);
        }

        void ResizeLeft(double dx)
        {
            var nextW = Math.Max(MinWidth, Width - dx);
            var actualDx = Width - nextW;
            Width = nextW;
            Left += actualDx;
        }
        void ResizeRight(double dx) => Width = Math.Max(MinWidth, Width + dx);
        void ResizeTop(double dy)
        {
            var nextH = Math.Max(MinHeight, Height - dy);
            var actualDy = Height - nextH;
            Height = nextH;
            Top += actualDy;
        }
        void ResizeBottom(double dy) => Height = Math.Max(MinHeight, Height + dy);

        Handle(HorizontalAlignment.Left, VerticalAlignment.Stretch, 8, double.NaN, new Thickness(m - 2, m + 12, 0, m + 12), Cursors.SizeWE, (dx, _) => ResizeLeft(dx));
        Handle(HorizontalAlignment.Right, VerticalAlignment.Stretch, 8, double.NaN, new Thickness(0, m + 12, m - 2, m + 12), Cursors.SizeWE, (dx, _) => ResizeRight(dx));
        Handle(HorizontalAlignment.Stretch, VerticalAlignment.Top, double.NaN, 8, new Thickness(m + 12, m - 2, m + 12, 0), Cursors.SizeNS, (_, dy) => ResizeTop(dy));
        Handle(HorizontalAlignment.Stretch, VerticalAlignment.Bottom, double.NaN, 8, new Thickness(m + 12, 0, m + 12, m - 2), Cursors.SizeNS, (_, dy) => ResizeBottom(dy));

        Handle(HorizontalAlignment.Left, VerticalAlignment.Top, 14, 14, new Thickness(m - 2, m - 2, 0, 0), Cursors.SizeNWSE, (dx, dy) => { ResizeLeft(dx); ResizeTop(dy); });
        Handle(HorizontalAlignment.Right, VerticalAlignment.Top, 14, 14, new Thickness(0, m - 2, m - 2, 0), Cursors.SizeNESW, (dx, dy) => { ResizeRight(dx); ResizeTop(dy); });
        Handle(HorizontalAlignment.Left, VerticalAlignment.Bottom, 14, 14, new Thickness(m - 2, 0, 0, m - 2), Cursors.SizeNESW, (dx, dy) => { ResizeLeft(dx); ResizeBottom(dy); });
        Handle(HorizontalAlignment.Right, VerticalAlignment.Bottom, 14, 14, new Thickness(0, 0, m - 2, m - 2), Cursors.SizeNWSE, (dx, dy) => { ResizeRight(dx); ResizeBottom(dy); });
    }

    FrameworkElement Header()
    {
        var listen = app.Listen;
        var session = listen.SessionId is { } id ? app.Store.Get(id) : null;
        if (Subtitles)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            buttons.Children.Add(Ui.IconButton(Icons.Notes, L("换成纪要"), () => app.SetView("notes"), Palette.NightText, 32, 16, onDark: true));
            if (listen.Listening)
            {
                var mic = Ui.IconButton(Icons.Mic, app.MicOn ? L("关闭麦克风") : L("打开麦克风"), () => app.SetMic(!app.MicOn),
                                        app.MicOn ? NightAccent : Palette.NightText, 32, 15, onDark: true);
                if (app.MicOn) mic.Background = new SolidColorBrush(Color.FromArgb(0x33, 0xE8, 0x55, 0x2B));
                buttons.Children.Add(Gap(mic, 6));
                var stop = Ui.IconButton("M7,7 H13 V13 H7 Z", L("结束"), app.RequestStop, NightAccent, 32, 14, fill: true, onDark: true);
                stop.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
                buttons.Children.Add(Gap(stop, 6));
            }
            else buttons.Children.Add(Gap(Ui.IconButton(Icons.Close, L("收起（继续听）"), Collapse, Palette.NightText, 32, 14, onDark: true), 6));
            return buttons;
        }
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        FrameworkElement? listening = null;
        if (listen.Listening && session is not null)
        {
            left.Children.Add(Ui.LiveDot());
            left.Children.Add(listening = Gap(Ui.Text(L("正在听"), 14, Palette.Ink, FontWeights.Bold, wrap: false), 8));
            Detach(clockText);
            clockText.FontSize = 13; clockText.Foreground = Palette.Secondary; clockText.HorizontalAlignment = HorizontalAlignment.Left;
            left.Children.Add(Gap(clockText, 8));
        }
        else
        {
            left.Children.Add(AppIcon.Small(18));
            left.Children.Add(Gap(Ui.Text(L("知了"), 14, Palette.Ink, FontWeights.Bold, wrap: false), 8));
        }
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        var posBtn = Ui.Button(app.Settings.NotesPosition == "center" ? "Kanan" : "Tengah", TogglePosition, Ui.Kind.Pale, height: 28);
        posBtn.MinWidth = 0; posBtn.Padding = new Thickness(10, 0, 10, 0); posBtn.FontSize = 12;
        right.Children.Add(posBtn);
        right.Children.Add(Gap(Ui.IconButton(Icons.Subtitles, L("换成字幕条"), () => app.SetView("subtitles"), Palette.Body, 34, 16), 4));
        var main = listen.Listening
            ? Ui.Button(L("结束"), app.RequestStop, Ui.Kind.Pale, Icons.Stop, 32, iconFill: true)
            : Ui.Button(L("开始听"), () => _ = app.ToggleListening(), Ui.Kind.Accent, Icons.Wave, 32);
        main.MinWidth = 0; main.Padding = new Thickness(12, 0, 12, 0);
        if (listen.Listening)
        {
            Snug(main);
            right.Children.Add(Gap(Snug(TrayFlyout.MicButton(app, panel: false)), 8));
        }
        right.Children.Add(Gap(main, 8));
        right.Children.Add(Gap(Ui.IconButton("M5,10 H15", L("收起（继续听）"), Collapse, Palette.Body, 34, 16), 4));
        var row = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(right, Dock.Right); DockPanel.SetDock(left, Dock.Left);
        row.Children.Add(right); row.Children.Add(left);
        left.ClipToBounds = true;
        if (listening is not null)
            row.SizeChanged += (_, e) =>
            {
                listening.Visibility = Visibility.Visible;
                left.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                right.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (left.DesiredSize.Width + right.DesiredSize.Width > e.NewSize.Width) listening.Visibility = Visibility.Collapsed;
            };
        row.Height = 56;
        row.Margin = new Thickness(18, 0, 10, 0);
        return row;
    }

    FrameworkElement Bars()
    {
        var stack = new StackPanel { Margin = new Thickness(12, 0, 12, 0) };
        void Add(FrameworkElement bar) { bar.Margin = new Thickness(0, 0, 0, 8); stack.Children.Add(bar); }
        (string, Action)? useLing = app.CanSwitchToLing ? (L("改用 Ling"), app.SwitchToLing) : null;
        var problem = app.Listen.Problem;
        if (problem is { } p)
        {
            var ling = app.Ling;
            var (title, body, settings) = ListenEngine.Words(p, app.Listen.ProblemStatus, ServiceLabel(), ling.HearName);
            var text = (title is null ? body : title.TrimEnd('。', '.') + " · " + body).TrimEnd('。', '.');
            if (p is LingException.Kind.Network or LingException.Kind.Timeout) Add(Ui.StatusLine(Ui.Tone.Waiting, text, useLing));
            else if (p == LingException.Kind.RateLimited || ListenEngine.IsServerError(p, app.Listen.ProblemStatus)) Add(Ui.StatusLine(Ui.Tone.Waiting, text));
            else if (settings) Add(Ui.StatusLine(Ui.Tone.NeedsYou, text, (p is LingException.Kind.InvalidKey or LingException.Kind.NoKey ? L("换 key") : L("设置"), app.ShowAISettings)));
            else Add(Ui.StatusLine(Ui.Tone.Waiting, text, (L("重试"), () => { app.Listen.ClearProblem(); _ = app.Ling.Check(); })));
        }
        var unreachable = app.Ling.Health.Failure?.Why == AICheck.Reason.Unreachable;
        var notesWait = app.Notes.Status is NotesEngine.State.Unreachable or NotesEngine.State.Updating && unreachable;
        var stalled = problem is null && app.Listen.Listening && app.Translator.GoogleOff && app.Translator.SentencesUntranslated;
        if (stalled)
            Add(Ui.StatusLine(Ui.Tone.Waiting, notesWait ? LF("译文和纪要等 %@ 恢复 · 字幕先显示原文", ServiceLabel())
                                                          : LF("译文等 %@ 恢复 · 字幕先显示原文", ServiceLabel())));
        if (app.Listen.Listening)
            switch (app.Notes.Status)
            {
                case NotesEngine.State.RateLimited when problem is null:
                    Add(Ui.StatusLine(Ui.Tone.Waiting, LF("%@ 很忙 · 纪要稍后补上，字幕照常", ServiceLabel())));
                    break;
                case NotesEngine.State.Unreachable or NotesEngine.State.Updating when unreachable && !stalled:
                    if (problem is not (LingException.Kind.Network or LingException.Kind.Timeout))
                    {
                        var until = NotesCoveredUntil();
                        var text = !app.Ling.Config.HearElsewhere ? LF("字幕和纪要等 %@ 恢复 · 连上后自动继续", ServiceLabel())
                            : until > 0 ? LF("纪要等 %@ 恢复 · 停在 %@，字幕照常", ServiceLabel(), Languages.Clock(until))
                                        : LF("纪要等 %@ 恢复 · 字幕照常", ServiceLabel());
                        Add(Ui.StatusLine(Ui.Tone.Waiting, text, useLing));
                    }
                    break;
                case NotesEngine.State.Failed:
                    Add(Ui.StatusLine(Ui.Tone.Info, L("这轮纪要没写好 · 下轮自动补上")));
                    break;
            }
        if (!app.Settings.ShowInCapture && !hiddenFromCapture)
            Add(Ui.InfoBar(Ui.Severity.Warning, null, L("Windows 没能把这个窗口从屏幕共享里藏起来，对方可能看得到。")));
        return stack;
    }

    string ServiceLabel() => app.Ling.ServiceLabel;

    double NotesCoveredUntil()
    {
        var lines = app.Listen.SessionId is { } id ? app.Store.Get(id)?.Lines : null;
        var covered = app.Notes.Notes.Covered;
        return lines is not null && covered > 0 && covered <= lines.Count ? lines[covered - 1].T : 0;
    }

    FrameworkElement LiveCard()
    {
        var listen = app.Listen;
        var line = listen.SessionId is { } id ? app.Store.Get(id)?.Lines.LastOrDefault() : null;
        var stack = new StackPanel();
        if (line is null)
        {
            stack.Children.Add(Ui.Text(listen.Listening ? L("等有人说话") : L("点“开始听”，电脑里播放的声音会变成双语字幕和纪要"), 14, Brushes.White, listen.Listening ? FontWeights.Bold : FontWeights.Normal));
            if (listen.Listening) stack.Children.Add(Gap(Ui.Text(L("电脑里一有人声，字幕就出来"), 12, Palette.NightText), 4, top: true));
        }
        else
        {
            var lines = app.Store.Get(listen.SessionId!)?.Lines ?? [];
            var number = app.Settings.SpeakerVoices && line.Speaker == "them" && SpeakerLabels.Numbers(lines).TryGetValue(line.Id, out var n) ? n : (int?)null;
            var who = line.Speaker == "me" ? L("你 · 同传") : number is { } k ? LF("说话人 %lld", k) : Ui.SpokenName(line.SrcLang);
            var whoRow = Ui.Row(8, Ui.Text(who, 12, NightAccent, wrap: false));
            whoRow.Children.Add(Gap(Ui.Text(listen.Listening && listen.Pending > 0 ? L("正在说") : Languages.Clock(line.T), 12, Palette.NightText, wrap: false), 8));
            stack.Children.Add(whoRow);
            if (line.Dst is not null && line.Dst != line.Src) stack.Children.Add(Gap(Ui.Text(line.Shown, 13, NightBody), 6, top: true));
            stack.Children.Add(Gap(Ui.Text(line.Dst ?? line.Shown, 16, Brushes.White, FontWeights.Bold), 6, top: true));
        }
        var liveScroll = new ScrollViewer
        {
            Content = stack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        liveScroll.ScrollToEnd();
        return new Border { Background = Palette.Night, CornerRadius = new CornerRadius(14), Padding = new Thickness(16, 12, 16, 12), Child = liveScroll, Height = 114 };
    }

    static readonly SolidColorBrush NightAccent = new(Color.FromRgb(0xFF, 0x8A, 0x5C)), NightBody = new(Color.FromRgb(0xD9, 0xDC, 0xE1));

    FrameworkElement TabRow()
    {
        var count = app.Listen.SessionId is { } id ? app.Store.Get(id)?.Lines.Count ?? 0 : 0;
        if (app.Settings.InterviewHelper)
            return Ui.Segmented([("notes", L("纪要")), ("interview", "Interview"), ("transcript", count > 0 ? $"{L("文字记录")} {count}" : L("文字记录"))], tab, t => { tab = t; Render(); }, fill: true, height: 30);
        return Ui.Segmented([("notes", L("纪要")), ("transcript", count > 0 ? $"{L("文字记录")} {count}" : L("文字记录"))], tab, t => { tab = t; Render(); }, fill: true, height: 30);
    }

    string? Due()
    {
        if (app.Notes.Status == NotesEngine.State.Updating && !app.Notes.Notes.IsEmpty) return L("正在整理纪要…");
        if (app.Notes.NextUpdate is { } next && app.Listen.Listening)
            return LF("%@ 秒后更新", Math.Max(1, (int)Math.Ceiling((next - DateTime.UtcNow).TotalSeconds)));
        return null;
    }

    FrameworkElement InterviewTabBody()
    {
        var stack = new StackPanel();
        stack.Children.Add(InterviewCard());
        return stack;
    }

    FrameworkElement InterviewCard()
    {
        var iv = app.Interview;
        var card = new StackPanel();
        var title = Ui.Text("Interview Helper", 14, Palette.Ink, FontWeights.Bold, wrap: false);
        var headerLeft = Ui.Row(8, title);
        if (iv.Status == InterviewHelper.State.Thinking)
            headerLeft.Children.Add(Gap(Ui.Badge("Thinking..."), 8));
        else if (iv.Status == InterviewHelper.State.Failed)
            headerLeft.Children.Add(Gap(Ui.Text("Gagal", 12, Palette.Danger, wrap: false), 8));

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(Ui.LinkText(iv.Locked ? "Unlock" : "Lock", iv.ToggleLock, 12));
        actions.Children.Add(Gap(Ui.LinkText(autoScrollEnabled ? "Pause Scroll" : "Auto Scroll", () =>
        {
            autoScrollEnabled = !autoScrollEnabled;
            if (autoScrollEnabled) { autoScrollResumeAt = DateTime.UtcNow; autoScrollTimer.Start(); }
            else autoScrollTimer.Stop();
            Render();
        }, 12), 10));
        if (app.Listen.SessionId is { } sid)
        {
            actions.Children.Add(Gap(Ui.LinkText("Singkat", () => iv.SuggestLatest(sid, "short"), 12), 10));
            actions.Children.Add(Gap(Ui.LinkText("Detail", () => iv.SuggestLatest(sid, "detail"), 12), 10));
            actions.Children.Add(Gap(Ui.LinkText("Regenerate", () => iv.SuggestLatest(sid, "auto"), 12), 10));
        }
        if (!string.IsNullOrEmpty(iv.AnswerEn))
            actions.Children.Add(Gap(Ui.LinkText("Copy", () => { try { Clipboard.SetText(iv.AnswerEn); } catch { } }, 12), 10));
        actions.Children.Add(Gap(Ui.LinkText("CV Settings", () => { app.ShowSettings(); app.SettingsPage("interview"); }, 12), 10));

        card.Children.Add(Ui.Spread(headerLeft, actions));

        if (iv.Locked)
        {
            var lockMsg = string.IsNullOrEmpty(iv.PendingQuestion)
                ? "Terkunci: jawaban tidak akan berubah sampai Anda klik Unlock / Next."
                : $"Terkunci · Ucapan baru: \"{iv.PendingQuestion}\"";
            var lockBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            lockBar.Children.Add(Ui.Text(lockMsg, 11, Palette.AccentText));
            if (!string.IsNullOrEmpty(iv.PendingQuestion) && app.Listen.SessionId is { } psid)
                lockBar.Children.Add(Gap(Ui.LinkText("Jawab Terbaru", () => iv.AnswerPending(psid), 11), 8));
            card.Children.Add(lockBar);
        }

        if (!string.IsNullOrEmpty(iv.Question))
        {
            var q = Ui.Text("HR: " + iv.Question, 12, Palette.Secondary);
            card.Children.Add(Gap(q, 8, top: true));
        }

        if (!string.IsNullOrEmpty(iv.AnswerEn))
        {
            var enLabel = Ui.Text("Suggested Answer (English)", 11, Palette.AccentText, FontWeights.SemiBold);
            card.Children.Add(Gap(enLabel, 8, top: true));
            var en = Ui.Text(iv.AnswerEn, 14, Palette.Ink);
            en.LineHeight = 22;
            card.Children.Add(Gap(en, 4, top: true));

            if (!string.IsNullOrEmpty(iv.MeaningId))
            {
                var idLabel = Ui.Text("Arti (Bahasa Indonesia)", 11, Palette.Secondary, FontWeights.SemiBold);
                card.Children.Add(Gap(idLabel, 8, top: true));
                var idText = Ui.Text(iv.MeaningId, 13, Palette.Body);
                idText.LineHeight = 20;
                card.Children.Add(Gap(idText, 4, top: true));
            }
        }
        else if (iv.Status == InterviewHelper.State.Failed && !string.IsNullOrEmpty(iv.Error))
        {
            card.Children.Add(Gap(Ui.Text(iv.Error, 12, Palette.Danger), 8, top: true));
        }
        else if (iv.Status != InterviewHelper.State.Thinking)
        {
            var hint = Ui.Text("Mulai Listen dan biarkan pewawancara berbicara. Draf jawaban bahasa Inggris (STAR / teknis) + artinya akan muncul otomatis setiap lawan bicara selesai satu kalimat.", 12, Palette.Secondary);
            card.Children.Add(Gap(hint, 8, top: true));
        }

        return new Border
        {
            Background = Palette.Surface,
            BorderBrush = Palette.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 14),
            Child = card,
        };
    }

    FrameworkElement NotesBody()
    {
        var notes = app.Notes.Notes;
        var body = new StackPanel();
        if (app.Settings.InterviewHelper) body.Children.Add(InterviewCard());
        if (notes.IsEmpty)
        {
            var heard = app.Listen.SessionId is { } id ? app.Store.Get(id)?.Lines.Count ?? 0 : 0;
            var status = app.Notes.Status;
            var keyProblem = status is NotesEngine.State.NoKey or NotesEngine.State.InvalidKey;
            if (app.Listen.Listening && !keyProblem && !(status == NotesEngine.State.Updating && heard > 0)) return Listening(heard);
            var (title, hint) = status switch
            {
                NotesEngine.State.Updating => (L("正在整理纪要…"), ""),
                NotesEngine.State.NoKey => (L("生成纪要需要 API key"), ""),
                NotesEngine.State.InvalidKey => (L("这个 key 无效，请检查是否复制完整，或重新创建一个"), ""),
                _ => ("", ""),
            };
            var empty = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 48, 0, 0) };
            if (title.Length > 0) { var t = Ui.Text(title, 14, Palette.Body); t.TextAlignment = TextAlignment.Center; empty.Children.Add(t); }
            if (hint.Length > 0) { var h = Ui.Text(hint, 13, Palette.Secondary); h.TextAlignment = TextAlignment.Center; empty.Children.Add(Gap(h, 4, top: true)); }
            body.Children.Add(empty);
            return body;
        }
        if (notes.Title is { Length: > 0 } title2) body.Children.Add(Ui.Text(title2, 18, Palette.Ink, FontWeights.Bold));
        if (notes.Summary.Length > 0) { var sum = Ui.Text(notes.Summary, 14, Palette.Body); sum.LineHeight = 24; body.Children.Add(Gap(sum, 8, top: true)); }
        for (int i = 0; i < notes.Topics.Count; i++)
        {
            var topic = notes.Topics[i];
            var time = Ui.Text(Languages.Clock(topic.Start), 12, Palette.AccentText, wrap: false);
            time.Width = 40; time.Margin = new Thickness(0, 2, 0, 0); time.VerticalAlignment = VerticalAlignment.Top;
            var head = Ui.Row(8, Ui.Text(topic.Title, 15, Palette.Ink));
            if (app.Listen.Listening && i == notes.Topics.Count - 1) head.Children.Add(Gap(Ui.Badge(L("正在讲")), 8));
            var points = new StackPanel { Children = { head } };
            foreach (var p in topic.Points) points.Children.Add(Gap(Ui.Text(p, 13, Palette.Secondary), 4, top: true));
            var dock = new DockPanel();
            DockPanel.SetDock(time, Dock.Left);
            dock.Children.Add(time); dock.Children.Add(points);
            body.Children.Add(Gap(dock, 18, top: true));
        }
        if (notes.Conclusions.Count > 0)
        {
            body.Children.Add(Gap(Ui.Text(L("结论"), 13, Palette.Secondary), 18, top: true));
            foreach (var c in notes.Conclusions) body.Children.Add(Gap(Bullet(c.Text), 4, top: true));
        }
        if (notes.Todos.Count > 0)
        {
            body.Children.Add(Gap(Ui.Text(L("待办"), 13, Palette.Secondary), 18, top: true));
            foreach (var todo in notes.Todos) body.Children.Add(Gap(Todo(todo), 6, top: true));
        }
        return body;
    }

    // MARK: Listening, no notes asked for yet (NotesViews.swift › NotesListeningView)

    readonly List<ScaleTransform> soundBars = [];
    readonly SolidColorBrush skeleton = new(SkeletonBase);
    int beat;
    static readonly Color SkeletonBase = Color.FromRgb(0xEE, 0xF0, 0xF3), SkeletonLight = Color.FromRgb(0xF7, 0xF8, 0xFA);
    static readonly SolidColorBrush Placeholder = Frozen(0xB8, 0xBD, 0xC6), ListeningRow = Frozen(0xFE, 0xF1, 0xEC), ChipFill = Frozen(0xF2, 0xF3, 0xF5);
    static readonly double[] levels = [0.35, 0.7, 1, 0.6, 0.3, 0.85, 0.5];

    static SolidColorBrush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    void Pulse()
    {
        if (soundBars.Count == 0) return;
        beat++;
        for (int i = 0; i < soundBars.Count; i++) soundBars[i].ScaleY = levels[(beat + i * 2) % levels.Length];
        skeleton.Color = beat % 2 == 0 ? SkeletonBase : SkeletonLight;
    }

    FrameworkElement Listening(int heard)
    {
        var body = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        var bars = new StackPanel { Orientation = Orientation.Horizontal, Height = 22, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < 4; i++)
        {
            var scale = new ScaleTransform(1, levels[(beat + i * 2) % levels.Length]);
            soundBars.Add(scale);
            bars.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = 3, Height = 22, RadiusX = 1.5, RadiusY = 1.5, Fill = Palette.Live, Margin = new Thickness(i == 0 ? 0 : 3, 0, 0, 0),
                RenderTransform = scale, RenderTransformOrigin = new Point(0.5, 0.5),
            });
        }
        var status = new DockPanel();
        DockPanel.SetDock(bars, Dock.Left);
        status.Children.Add(bars);
        if (heard > 0)
        {
            var count = Ui.Text(LF("已听到 %lld 句", heard), 12, Palette.Tertiary, wrap: false);
            count.VerticalAlignment = VerticalAlignment.Center; count.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(count, Dock.Right);
            status.Children.Add(count);
        }
        var say = Ui.Text(L("有人开口后，约半分钟出第一版"), 13, Palette.Ink);
        say.VerticalAlignment = VerticalAlignment.Center; say.Margin = new Thickness(12, 0, 0, 0);
        status.Children.Add(say);
        body.Children.Add(new Border { Background = ListeningRow, CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12, 14, 12), Child = status });

        var summary = Ui.Stack(10, Ui.Text(L("总结"), 15, Placeholder, FontWeights.Bold), SkeletonBar(0.94, 10), SkeletonBar(0.8, 10), SkeletonBar(0.56, 10));
        body.Children.Add(Gap(summary, 22, top: true));
        var later = TopicSlot("--:--", [0.4, 0.76]);
        later.Opacity = 0.6;
        var topics = Ui.Stack(12, Ui.Text(L("议题"), 15, Placeholder, FontWeights.Bold), TopicSlot("00:00", [0.52, 0.88, 0.7]), later);
        body.Children.Add(Gap(topics, 22, top: true));

        var chips = new WrapPanel { Margin = new Thickness(0, 26, 0, 0) };
        var lead = Ui.Text(L("会整理出"), 12, Palette.Tertiary, wrap: false);
        lead.Margin = new Thickness(0, 4, 6, 10);
        chips.Children.Add(lead);
        foreach (var t in new[] { L("结论"), L("待办"), L("人名和术语"), L("鱼骨图") })
            chips.Children.Add(new Border { Background = ChipFill, CornerRadius = new CornerRadius(11), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 6), Child = Ui.Text(t, 12, Palette.Secondary, wrap: false) });
        body.Children.Add(chips);
        return body;
    }

    FrameworkElement SkeletonBar(double fraction, double height)
    {
        var grid = new Grid { Height = height };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fraction, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - fraction, GridUnitType.Star) });
        grid.Children.Add(new Border { Background = skeleton, CornerRadius = new CornerRadius(Math.Min(6, height / 2)) });
        return grid;
    }

    FrameworkElement TopicSlot(string time, double[] lines)
    {
        var bars = new StackPanel();
        for (int i = 0; i < lines.Length; i++) bars.Children.Add(Gap(SkeletonBar(lines[i], i == 0 ? 11 : 8), i == 0 ? 0 : 8, top: true));
        var clock = Ui.Text(time, 12, Placeholder, wrap: false);
        clock.VerticalAlignment = VerticalAlignment.Top; clock.Margin = new Thickness(0, -2, 12, 0);
        clock.Typography.NumeralAlignment = FontNumeralAlignment.Tabular;
        var dock = new DockPanel { Margin = new Thickness(14) };
        DockPanel.SetDock(clock, Dock.Left);
        dock.Children.Add(clock); dock.Children.Add(bars);
        var grid = new Grid();
        grid.Children.Add(new System.Windows.Shapes.Rectangle { Stroke = Palette.Line, StrokeThickness = 1.5, StrokeDashArray = new DoubleCollection { 5 / 1.5, 4 / 1.5 }, RadiusX = 12, RadiusY = 12 });
        grid.Children.Add(dock);
        return grid;
    }

    FrameworkElement Transcript()
    {
        var lines = app.Listen.SessionId is { } id ? app.Store.Get(id)?.Lines ?? [] : [];
        var body = new StackPanel();
        var sid = app.Listen.SessionId;
        var latest = lines.Count > 0 ? lines[^1].Id : null;
        foreach (var (l, who, ink, place) in Speakers(lines, app.Settings.SpeakerVoices))
            body.Children.Add(TranscriptRow(l, who, ink, place, revert: sid is null ? null : f => app.Fixes.Revert(f, l.Id, sid), open: l.Id == latest && app.Listen.Listening));
        return body;
    }

    internal static IEnumerable<(TranscriptLine line, string? who, Brush? ink, bool place)> Speakers(IReadOnlyList<TranscriptLine> lines, bool voices)
    {
        var numbers = voices ? SpeakerLabels.Numbers(lines) : [];
        var both = Places.HeardBoth(lines);
        string? last = null;
        foreach (var l in lines.OrderBy(x => x.T))
        {
            var key = l.Speaker == "me" ? "me" : (numbers.TryGetValue(l.Id, out var n) ? $"n{n}" : "them") + (both ? "|" + l.Via : "");
            string? who = null; Brush? ink = null;
            var place = false;
            if (key != last)
            {
                place = both && l.Speaker != "me";
                if (key == "me") { who = L("你"); ink = Palette.AccentText; }
                else if (numbers.TryGetValue(l.Id, out var m)) { who = LF("说话人 %lld", m); ink = Palette.Speaker(m); }
                else if (numbers.Count > 0 && l.Via != "room") { who = L("未识别"); ink = Palette.Tertiary; }
            }
            last = key;
            yield return (l, who, ink, place);
        }
    }

    internal static FrameworkElement TranscriptRow(TranscriptLine l, string? who = null, Brush? ink = null, bool place = false, Action<double>? play = null,
        Action<LineFix>? revert = null, bool open = false, Action? edit = null, FrameworkElement? editor = null,
        IReadOnlyList<string>? terms = null, bool found = false)
    {
        var text = new StackPanel { Margin = new Thickness(0, who is null && !place ? 0 : 6, 0, 12), Background = Brushes.Transparent };
        var time = Ui.Text(Languages.Clock(l.T), 12, play is null ? Palette.Tertiary : Palette.TimeLink, wrap: false);
        if (play is not null)
        {
            time.Tag = "time";
            time.Cursor = System.Windows.Input.Cursors.Hand;
            time.ToolTip = L("从这里播放");
            time.MouseLeftButtonDown += (_, e) => { e.Handled = true; play(l.T); };
            time.MouseEnter += (_, _) => time.TextDecorations = TextDecorations.Underline;
            time.MouseLeave += (_, _) => time.TextDecorations = null;
            System.Windows.Automation.AutomationProperties.SetName(time, L("从这里播放") + " " + time.Text);
        }
        var head = Ui.Row(8, time);
        if (place) head.Children.Insert(0, PlaceTag(l));
        if (who is not null) head.Children.Insert(0, l.Speaker == "me" ? MeTag(who, ink) : Ui.Text(who, 12, ink ?? Palette.Secondary, wrap: false));
        for (int i = 1; i < head.Children.Count; i++) ((FrameworkElement)head.Children[i]).Margin = new Thickness(i == 1 && place && who is not null ? 6 : 8, 0, 0, 0);
        text.Children.Add(head);
        var translated = !string.IsNullOrEmpty(l.Dst) && l.Dst != l.Src && l.Dst != l.Shown;
        if (editor is not null)
        {
            text.Children.Add(Gap(editor, 3, top: true));
            return text;
        }
        terms ??= [];
        text.Children.Add(Gap(FixViews.Mark(FixViews.LineText(l, translated ? 13 : 15, translated ? Palette.Secondary : Palette.Ink), terms, found), 3, top: true));
        if (translated) text.Children.Add(Gap(FixViews.Mark(Ui.Text(l.Dst!, 15, Palette.Ink), terms, found), 2, top: true));
        var hasFixes = revert is not null && (l.Fixes ?? []).Any(f => f.Applied);
        if (hasFixes || edit is not null)
        {
            var words = FixViews.FixedWords(l, revert ?? (_ => { }), edit);
            words.Visibility = open && hasFixes ? Visibility.Visible : Visibility.Collapsed;
            text.Children.Add(words);
            if (!open)
            {
                text.MouseEnter += (_, _) => words.Visibility = Visibility.Visible;
                text.MouseLeave += (_, _) => words.Visibility = Visibility.Collapsed;
            }
        }
        return text;
    }

    static FrameworkElement MeTag(string who, Brush? ink)
    {
        var tag = Ui.Row(5, Ui.Text(who, 12, ink ?? Palette.AccentText, FontWeights.SemiBold, wrap: false), new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x73, 0xE8, 0x55, 0x2B)), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 0, 5, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = Ui.Text(L("同传"), 10, Palette.AccentText, wrap: false),
        });
        tag.ToolTip = L("按住说话键说的，对方听到的是译文");
        return tag;
    }

    internal static FrameworkElement PlaceTag(TranscriptLine l)
    {
        var room = l.Via == "room";
        return new Border
        {
            Background = room ? Palette.Mica : Brushes.Transparent, BorderBrush = room ? Brushes.Transparent : Palette.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 0, 5, 1), VerticalAlignment = VerticalAlignment.Center,
            Child = Ui.Text(Places.Place(l), 11, Palette.Secondary, wrap: false),
            ToolTip = room ? L("会议室的麦克风听到的") : L("电脑里放出来的"),
        };
    }

    ContentControl ask = new(), toast = new();
    string? askKey, toastKey;

    FrameworkElement? AskCard((TranscriptLine Line, LineFix Fix, int Position, int Of)? asking)
    {
        if (asking is not { } a || app.Listen.SessionId is not { } id) return null;
        var card = FixViews.ConfirmCard(a.Line, a.Fix, a.Of, yes => app.Fixes.Answer(a.Fix, yes, id), () => app.Fixes.Later(a.Fix, id));
        card.Margin = new Thickness(12, 0, 12, 8);
        return card;
    }

    FrameworkElement Footer()
    {
        var visible = app.Settings.ShowInCapture || !hiddenFromCapture;
        FrameworkElement left = Ui.Row(6, Ui.Icon(visible ? Icons.Eye : Icons.EyeOff, 15, Palette.Secondary),
            Ui.Text(visible ? L("共享屏幕时对方看得到") : L("屏幕共享里看不到"), 12, Palette.Secondary, wrap: false));
        Detach(dueText);
        dueText.FontSize = 12; dueText.Foreground = Palette.Secondary; dueText.VerticalAlignment = VerticalAlignment.Center;
        FrameworkElement right = app.Settings.ShowInCapture ? Ui.Badge(L("对方可见")) : dueText;
        var row = Ui.Spread(left, right);
        row.Height = 40;
        row.Margin = new Thickness(18, 0, 14, 2);
        return row;
    }

    // MARK: The subtitle bar

    FrameworkElement SubtitleFrame()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(header, 1);
        header.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(live);
        grid.Children.Add(header);
        return Ui.Floating(new Border { Padding = new Thickness(22, 14, 14, 16), Child = grid }, new SolidColorBrush(Color.FromArgb(0xF2, 0x1B, 0x1D, 0x22)), 16, dark: true);
    }

    FrameworkElement SubtitleLine()
    {
        var listen = app.Listen;
        var session = listen.SessionId is { } id ? app.Store.Get(id) : null;
        var line = session?.Lines.LastOrDefault();
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        if (listen.Listening && app.ConfirmingEnd)
        {
            text.Children.Add(Ui.Text(L("结束这场会议？"), 15, Brushes.White, FontWeights.Bold));
            text.Children.Add(Gap(Ui.Text(ConfirmEndDetail(), 12, Palette.NightText), 2, top: true));
            var buttons = Ui.Row(8, Ui.Button(L("继续记录"), app.CancelStop, height: 32), Ui.Button(L("结束会议"), () => _ = app.StopListening(), Ui.Kind.Pale, Icons.Stop, 32, iconFill: true));
            buttons.Margin = new Thickness(0, 8, 0, 0);
            text.Children.Add(buttons);
            return text;
        }
        if (listen.Listening && app.Ending is not null)
        {
            Detach(endingNotice);
            endingNotice.Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0xA5, 0x8C));
            endingNotice.Margin = new Thickness(0, 0, 0, 4);
            text.Children.Add(endingNotice);
            Tick();
        }
        if (line is null)
            text.Children.Add(Ui.Text(listen.Listening ? L("等有人说话") : L("点“开始听”，电脑里播放的声音会变成双语字幕和纪要"), 15, Palette.NightText));
        else
        {
            var number = app.Settings.SpeakerVoices && line.Speaker == "them" && SpeakerLabels.Numbers(session!.Lines).TryGetValue(line.Id, out var n) ? n : (int?)null;
            var who = line.Speaker == "me" ? L("你 · 同传") : number is { } k ? LF("说话人 %lld", k) : null;
            var top = new TextBlock { FontFamily = Palette.Font, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Palette.NightText };
            if (who is not null) top.Inlines.Add(new System.Windows.Documents.Run(who + "  ") { Foreground = NightAccent });
            if (line.Dst is not null && line.Dst != line.Src) top.Inlines.Add(new System.Windows.Documents.Run(line.Shown));
            if (top.Inlines.Count > 0) text.Children.Add(top);
            text.Children.Add(Gap(Ui.Text(line.Dst ?? line.Shown, app.Settings.SubtitleSize, Brushes.White, FontWeights.Bold), 4, top: true));
        }
        return text;
    }

    // MARK: Bits

    static T Gap<T>(T e, double size, bool top = false) where T : FrameworkElement
    {
        e.Margin = top ? new Thickness(0, size, 0, 0) : new Thickness(size, 0, 0, 0);
        return e;
    }

    static Button Snug(Button b)
    {
        b.Padding = new Thickness(10, 0, 10, 0);
        if (b.Content is StackPanel { Children: var kids })
            foreach (var t in kids.OfType<TextBlock>()) { t.FontSize = 13; t.Margin = new Thickness(t.Margin.Left > 0 ? 6 : 0, 0, 0, 0); }
        return b;
    }

    static FrameworkElement Bullet(string text)
    {
        var dock = new DockPanel();
        var dot = Ui.Text("·", 14, Palette.Body, wrap: false);
        dot.Width = 12;
        DockPanel.SetDock(dot, Dock.Left);
        dock.Children.Add(dot);
        dock.Children.Add(Ui.Text(text, 14, Palette.Body));
        return dock;
    }

    internal static FrameworkElement Todo(NoteItem todo)
    {
        var dock = new DockPanel();
        var box = new Border { Width = 16, Height = 16, BorderBrush = Palette.Secondary, BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 2, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(box, Dock.Left);
        dock.Children.Add(box);
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, FontFamily = Palette.Font, Foreground = Palette.Ink };
        text.Inlines.Add(new System.Windows.Documents.Run(todo.Text));
        if (todo.OwnerShown is { } owner) text.Inlines.Add(new System.Windows.Documents.Run($" · {owner}") { Foreground = Palette.Secondary });
        dock.Children.Add(text);
        return dock;
    }
}
