#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

#nullable enable

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using ShareX.AvaloniaUI.Integration;
using ShareX.AvaloniaUI.Theming;
using ShareX.HelpersLib;
using ShareX.Icons;
using ShareX.ScreenCaptureLib.Localization;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingRectangle = System.Drawing.Rectangle;

namespace ShareX.ScreenCaptureLib;

public partial class ScreenRecordWindow : Window, IDisposable
{
    private const int BorderPixels = 1;
    private const int ToolbarGapPixels = 3;
    private const int InsideToolbarMargin = 8;
    private const double GripWidth = 24;
    private const double TimerWidth = 112;
    private const double ActionButtonWidth = 86;
    private const double CompactActionButtonWidth = 40;
    private const int ActionButtonCount = 4;
    private const double ToolbarWidth = GripWidth + TimerWidth + ActionButtonWidth * ActionButtonCount + 5;
    private const double ToolbarHeight = 42;

    private readonly DrawingRectangle _regionRectangle;
    private readonly int _captureWidth;
    private readonly int _captureHeight;
    private readonly DispatcherTimer _refreshTimer;
    private readonly NativeMenu _trayMenu;
    private readonly NativeMenuItem _trayStartItem;
    private readonly NativeMenuItem _trayPauseItem;
    private readonly NativeMenuItem _trayRestartItem;
    private readonly NativeMenuItem _trayAbortItem;
    private readonly TrayIcon _trayIcon;
    private readonly IDisposable _trayIconRegistration;

    private volatile ScreenRecordingStatus _status;
    private volatile bool _disposed;
    private readonly Dictionary<NativeMenuItem, string> _trayMenuIconKeys = new();
    private ScrollingCaptureRegionWindow? _regionWindow;
    private IBrush _regionAccentBrush = Brushes.Goldenrod;
    private bool _isDraggingToolbar;
    private bool _adjustingPosition;
    private bool _closed;
    private int _lastIconStatus = -1;
    private int _restartRequested;
    private bool _activateWindow = true;
    private bool _showRecordingTimer = true;
    private bool _showRecordingButtonLabels = true;

    public event Action? StopRequested;
    public event Action? PauseRequested;
    public event Action? ResumeRequested;
    public bool UseInProcessPause { get; set; }
    public bool ExcludeFromCapture { get; set; }

    public ScreenRecordingStatus Status
    {
        get => _status;
        private set => _status = value;
    }

    public TimeSpan Countdown { get; set; }
    public bool IsCountdown { get; private set; }
    public Stopwatch Timer { get; } = new();
    public ManualResetEvent RecordResetEvent { get; } = new(false);

    public bool ActivateWindow
    {
        get => _activateWindow;
        set
        {
            _activateWindow = value;
            ShowActivated = value;
        }
    }

    public float Duration { get; set; }
    public bool AskConfirmationOnAbort { get; set; }
    public bool IsDisposed => _disposed;

    public bool ShowRecordingTimer
    {
        get => _showRecordingTimer;
        set
        {
            if (_showRecordingTimer == value)
            {
                return;
            }

            _showRecordingTimer = value;
            TimerDragHandle.IsVisible = value;
            RecorderControls.ColumnDefinitions[0].Width = new GridLength(value ? TimerWidth : 0);
            UpdateToolbarSize();
        }
    }

    private double CurrentToolbarWidth => ToolbarWidth - TimerWidth +
        (ShowRecordingTimer ? TimerWidth : 0) -
        (ShowRecordingButtonLabels ? 0 : (ActionButtonWidth - CompactActionButtonWidth) * ActionButtonCount);

    private double DisplayedToolbarWidth => AbortConfirmation.IsVisible ? ToolbarWidth : CurrentToolbarWidth;

    public bool ShowRecordingButtonLabels
    {
        get => _showRecordingButtonLabels;
        set
        {
            if (_showRecordingButtonLabels == value)
            {
                return;
            }

            _showRecordingButtonLabels = value;
            StartText.IsVisible = value;
            PauseText.IsVisible = value;
            RestartText.IsVisible = value;
            AbortText.IsVisible = value;
            UpdateActionToolTips();

            double buttonWidth = value ? ActionButtonWidth : CompactActionButtonWidth;
            foreach (Button button in new[] { StartButton, PauseButton, RestartButton, AbortButton })
            {
                button.Width = buttonWidth;
                button.MinWidth = buttonWidth;
            }

            UpdateToolbarSize();
        }
    }

    public DrawingRectangle RecordingRegion => _regionRectangle;

    public ScreenRecordWindow()
        : this(new DrawingRectangle(0, 0, 640, 360))
    {
    }

    public ScreenRecordWindow(DrawingRectangle regionRectangle)
    {
        _regionRectangle = regionRectangle;
        _captureWidth = regionRectangle.Width;
        _captureHeight = regionRectangle.Height;

        InitializeComponent();
        RequestedThemeVariant = ThemeManager.GetCurrentTheme();
        ApplyToolWindowStyle();
        Width = DisplayedToolbarWidth;
        Height = ToolbarHeight;
        Position = CalculateInitialToolbarPosition();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _refreshTimer.Tick += (_, _) => UpdateTimer();

        _trayStartItem = new NativeMenuItem(Strings.ScreenRecordForm_Start);
        _trayPauseItem = new NativeMenuItem(Strings.Pause);
        _trayRestartItem = new NativeMenuItem(Strings.ScreenRecordWindow_Restart);
        _trayAbortItem = new NativeMenuItem(Strings.ScreenRecordWindow_Abort);
        _trayStartItem.Click += (_, _) => RunOnUIThread(StartStopRecording);
        _trayPauseItem.Click += (_, _) => RunOnUIThread(PauseResumeRecording);
        _trayRestartItem.Click += (_, _) => RunOnUIThread(RestartRecording);
        _trayAbortItem.Click += (_, _) => RunOnUIThread(RequestAbortRecording);

        SetTrayMenuIcon(_trayStartItem, AppIcons.CirclePlay);
        SetTrayMenuIcon(_trayPauseItem, AppIcons.Pause);
        SetTrayMenuIcon(_trayRestartItem, AppIcons.Reset);
        SetTrayMenuIcon(_trayAbortItem, AppIcons.Close);

        _trayMenu = new NativeMenu();
        foreach (NativeMenuItem item in new[] { _trayStartItem, _trayPauseItem, _trayRestartItem, _trayAbortItem }) _trayMenu.Items.Add(item);
        _trayMenu.NeedsUpdate += (_, _) => RefreshTrayMenuIcons();

        _trayIcon = new TrayIcon
        {
            Menu = _trayMenu,
            ToolTipText = "ShareX",
            IsVisible = false
        };
        _trayIcon.Clicked += OnTrayIconMouseClick;
        _trayIconRegistration = DesktopServices.RegisterTrayIcon(_trayIcon);

        StartButton.Click += (_, _) => StartStopRecording();
        PauseButton.Click += (_, _) => PauseResumeRecording();
        RestartButton.Click += (_, _) => RestartRecording();
        AbortButton.Click += (_, _) => RequestAbortRecording();
        CancelAbortButton.Click += (_, _) => ShowAbortConfirmation(false);
        ConfirmAbortButton.Click += (_, _) => AbortRecording();

        DragGrip.PointerPressed += OnDragHandlePointerPressed;
        TimerDragHandle.PointerPressed += OnDragHandlePointerPressed;
        AbortConfirmationDragArea.PointerPressed += OnDragHandlePointerPressed;

        Opened += OnOpened;
        PositionChanged += OnPositionChanged;
        Closed += OnClosed;

        UpdateTimer();
        ChangeState(ScreenRecordState.Waiting);
    }

    public void StartStopRecording()
    {
        if (Status == ScreenRecordingStatus.Working)
        {
            AbortRecording();
        }
        else if (Status == ScreenRecordingStatus.Recording)
        {
            Status = ScreenRecordingStatus.Stopped;
            OnStopRequested();
        }
        else if (Status == ScreenRecordingStatus.Paused)
        {
            Status = ScreenRecordingStatus.Stopped;
            if (UseInProcessPause) OnStopRequested();
            RecordResetEvent.Set();
        }
        else
        {
            RecordResetEvent.Set();
        }
    }

    public void PauseResumeRecording()
    {
        if (Status == ScreenRecordingStatus.Recording)
        {
            Status = ScreenRecordingStatus.Paused;
            RecordResetEvent.Reset();
            if (UseInProcessPause)
            {
                PauseRequested?.Invoke();
                StopRecordingTimer();
                UpdateUI();
            }
            else OnStopRequested();
        }
        else if (Status == ScreenRecordingStatus.Paused && UseInProcessPause)
        {
            ResumeRequested?.Invoke();
            Status = ScreenRecordingStatus.Recording;
            Timer.Start();
            _refreshTimer.Start();
            UpdateTimer();
            UpdateUI();
        }
        else
        {
            RecordResetEvent.Set();
        }
    }

    public void AbortRecording()
    {
        ShowAbortConfirmation(false);
        Status = ScreenRecordingStatus.Aborted;
        OnStopRequested();
        RecordResetEvent.Set();
    }

    public void RestartRecording()
    {
        if (Status is not (ScreenRecordingStatus.Recording or ScreenRecordingStatus.Paused))
        {
            return;
        }

        bool stopActiveRecording = Status == ScreenRecordingStatus.Recording || (UseInProcessPause && Status == ScreenRecordingStatus.Paused);

        Interlocked.Exchange(ref _restartRequested, 1);
        Status = ScreenRecordingStatus.Waiting;
        Timer.Reset();
        IsCountdown = false;
        StopRecordingTimer();
        UpdateUI();

        if (stopActiveRecording)
        {
            OnStopRequested();
        }

        RecordResetEvent.Set();
    }

    public bool ConsumeRestartRequest() => Interlocked.Exchange(ref _restartRequested, 0) != 0;

    public bool RestartRequested => Volatile.Read(ref _restartRequested) != 0;

    public void StartCountdown(int milliseconds)
    {
        IsCountdown = true;
        Countdown = TimeSpan.FromMilliseconds(milliseconds);
        Timer.Start();
        _refreshTimer.Start();
        UpdateTimer();
    }

    public void StartRecordingTimer()
    {
        if (IsCountdown)
        {
            Timer.Reset();
            IsCountdown = false;
        }

        if (Duration > 0)
        {
            IsCountdown = true;
            Countdown = TimeSpan.FromSeconds(Duration);
        }

        SetRecordingAccent(Brushes.Red);
        Timer.Start();
        _refreshTimer.Start();
        UpdateTimer();
    }

    public void StopRecordingTimer()
    {
        Timer.Stop();
        _refreshTimer.Stop();
        UpdateTimer();
    }

    public void ChangeState(ScreenRecordState state)
    {
        InvokeSafe(() =>
        {
            switch (state)
            {
                case ScreenRecordState.Waiting:
                    SetTrayText("ShareX - " + Strings.ScreenRecordForm_StartRecording_Waiting___);
                    SetTrayIcon(TrayIconImage.CreateIconBytes(AppIcons.VideoOff, DrawingColor.Gold));
                    SetTrayMenuEnabled(false);
                    _trayIcon.IsVisible = true;
                    break;
                case ScreenRecordState.BeforeStart:
                    SetTrayMenuEnabled(true);
                    UpdateUI();
                    break;
                case ScreenRecordState.AfterStart:
                    Status = ScreenRecordingStatus.Working;
                    UpdateUI();
                    break;
                case ScreenRecordState.AfterRecordingStart:
                    Status = ScreenRecordingStatus.Recording;
                    StartRecordingTimer();
                    UpdateUI();
                    break;
                case ScreenRecordState.RecordingEnd:
                    StopRecordingTimer();
                    UpdateUI();
                    break;
                case ScreenRecordState.Encoding:
                    Hide();
                    _regionWindow?.Hide();
                    SetTrayMenuEnabled(false);
                    SetTrayText("ShareX - " + Strings.ScreenRecordForm_StartRecording_Encoding___);
                    SetTrayIcon(TrayIconImage.CreateIconBytes(AppIcons.FileVideo));
                    break;
            }
        });
    }

    public void ChangeStateProgress(int progress)
    {
        InvokeSafe(() =>
        {
            SetTrayText($"ShareX - {Strings.ScreenRecordForm_StartRecording_Encoding___} {progress}%");

            if (!_trayIcon.IsVisible || _lastIconStatus == progress)
            {
                return;
            }

            byte[] icon;
            if (progress >= 0)
            {
                try
                {
                    icon = Helpers.GetProgressIconBytes(progress, DrawingColor.FromArgb(140, 0, 36));
                }
                catch (Exception ex)
                {
                    DebugHelper.WriteException(ex);
                    progress = -1;
                    if (_lastIconStatus == progress)
                    {
                        return;
                    }
                    icon = TrayIconImage.CreateIconBytes(AppIcons.FileVideo);
                }
            }
            else
            {
                icon = TrayIconImage.CreateIconBytes(AppIcons.FileVideo);
            }

            SetTrayIcon(icon);
            _lastIconStatus = progress;
        });
    }

    public void InvokeSafe(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.InvokeAsync(action).GetAwaiter().GetResult();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshTimer.Stop();
        if (Dispatcher.UIThread.CheckAccess())
        {
            CloseRegionWindow();
        }
        _trayIcon.IsVisible = false;
        _trayIcon.Clicked -= OnTrayIconMouseClick;
        _trayIconRegistration.Dispose();
        DisposeTrayMenuIcons();
        RecordResetEvent.Dispose();
        GC.SuppressFinalize(this);
    }

    private void UpdateTimer()
    {
        if (_disposed)
        {
            return;
        }

        TimeSpan value;
        if (IsCountdown)
        {
            value = Countdown - Timer.Elapsed;
            if (value < TimeSpan.Zero)
            {
                value = TimeSpan.Zero;
            }
        }
        else
        {
            value = Timer.Elapsed;
        }

        TimerText.Text = value.ToString("mm\\:ss\\:ff");
    }

    private void UpdateUI()
    {
        ShowAbortConfirmation(false);

        switch (Status)
        {
            case ScreenRecordingStatus.Working:
                SetTrayText("ShareX - " + Strings.ScreenRecordForm_StartRecording_Click_tray_icon_to_stop_recording_);
                SetTrayIcon(TrayIconImage.CreateIconBytes(AppIcons.Video, DrawingColor.Red));
                StartText.Text = Strings.ScreenRecordForm_Stop;
                StartIcon.Icon = AppIcons.Stop;
                _trayStartItem.Header = Strings.ScreenRecordForm_Stop;
                SetTrayMenuIcon(_trayStartItem, AppIcons.Stop);
                SetTrayMenuIcon(_trayPauseItem, AppIcons.Pause);
                RestartButton.IsEnabled = false;
                _trayRestartItem.IsEnabled = false;
                SetRecordingAccent(Brushes.Goldenrod);
                break;

            case ScreenRecordingStatus.Waiting:
            case ScreenRecordingStatus.Paused:
                bool paused = Status == ScreenRecordingStatus.Paused;
                SetTrayText("ShareX - " + (paused
                    ? Strings.ScreenRecordForm_StartRecording_Click_tray_icon_to_stop_recording_
                    : Strings.ScreenRecordForm_StartRecording_Click_tray_icon_to_start_recording_));
                SetTrayIcon(TrayIconImage.CreateIconBytes(AppIcons.VideoOff, DrawingColor.Gold));
                StartText.Text = paused ? Strings.ScreenRecordForm_Stop : Strings.ScreenRecordForm_Start;
                StartIcon.Icon = paused ? AppIcons.Stop : AppIcons.CirclePlay;
                _trayStartItem.Header = StartText.Text;
                SetTrayMenuIcon(_trayStartItem, paused ? AppIcons.Stop : AppIcons.CirclePlay);
                PauseText.Text = Strings.Resume;
                PauseIcon.Icon = AppIcons.Play;
                _trayPauseItem.Header = Strings.Resume;
                SetTrayMenuIcon(_trayPauseItem, AppIcons.Play);
                RestartButton.IsEnabled = paused;
                _trayRestartItem.IsEnabled = paused;
                SetRecordingAccent(Brushes.Goldenrod);
                break;

            case ScreenRecordingStatus.Recording:
                SetTrayIcon(TrayIconImage.CreateIconBytes(AppIcons.Video, DrawingColor.Red));
                StartText.Text = Strings.ScreenRecordForm_Stop;
                StartIcon.Icon = AppIcons.Stop;
                _trayStartItem.Header = Strings.ScreenRecordForm_Stop;
                SetTrayMenuIcon(_trayStartItem, AppIcons.Stop);
                PauseText.Text = Strings.Pause;
                PauseIcon.Icon = AppIcons.Pause;
                _trayPauseItem.Header = Strings.Pause;
                SetTrayMenuIcon(_trayPauseItem, AppIcons.Pause);
                RestartButton.IsEnabled = true;
                _trayRestartItem.IsEnabled = true;
                break;
        }

        UpdateActionToolTips();
    }

    private void UpdateActionToolTips()
    {
        ToolTip.SetTip(StartButton, ShowRecordingButtonLabels ? null : StartText.Text);
        ToolTip.SetTip(PauseButton, ShowRecordingButtonLabels ? null : PauseText.Text);
        ToolTip.SetTip(RestartButton, ShowRecordingButtonLabels ? null : RestartText.Text);
        ToolTip.SetTip(AbortButton, ShowRecordingButtonLabels ? null : AbortText.Text);
    }

    private void RequestAbortRecording()
    {
        if (AskConfirmationOnAbort)
        {
            ShowAbortConfirmation(true);
        }
        else
        {
            AbortRecording();
        }
    }

    private void ShowAbortConfirmation(bool show)
    {
        RecorderControls.IsVisible = !show;
        AbortConfirmation.IsVisible = show;
        UpdateToolbarSize();
    }

    private void UpdateToolbarSize()
    {
        double width = DisplayedToolbarWidth;
        Toolbar.Width = width;
        Width = width;
        Height = ToolbarHeight;

        if (IsVisible)
        {
            Dispatcher.UIThread.Post(ClampToScreen, DispatcherPriority.Loaded);
        }
    }

    private void OnStopRequested()
    {
        StopRequested?.Invoke();
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        PixelPoint initialPosition = CalculateInitialToolbarPosition();
        Position = initialPosition;
        Helpers.EnsureWindowPosition(this, initialPosition.X, initialPosition.Y);
        WindowGeometryLog.Record(this, "Screen recording toolbar",
            new DrawingRectangle(initialPosition.X, initialPosition.Y, 0, 0));
        ApplyCaptureExclusion();
        ShowRegionWindow();
        Dispatcher.UIThread.Post(() =>
        {
            ClampToScreen();
            SyncRegionWindowOrder();
        }, DispatcherPriority.Loaded);

        if (ActivateWindow)
        {
            Activate();
        }
    }

    private void OnPositionChanged(object? sender, PixelPointEventArgs e)
    {
        if (_disposed || _closed || _adjustingPosition || _isDraggingToolbar)
        {
            return;
        }

        Dispatcher.UIThread.Post(ClampToScreen, DispatcherPriority.Loaded);
    }

    private PixelPoint CalculateInitialToolbarPosition()
    {
        PixelRect regionBounds = new(_regionRectangle.X, _regionRectangle.Y, _regionRectangle.Width, _regionRectangle.Height);
        Avalonia.Platform.Screen? screen = GetScreenForBounds(regionBounds);
        if (screen == null)
        {
            return new PixelPoint(_regionRectangle.X, _regionRectangle.Y);
        }

        PixelRect work = screen.WorkingArea;
        double scaling = Math.Max(0.5, screen.Scaling);
        int toolbarWidth = (int)Math.Ceiling(DisplayedToolbarWidth * scaling);
        int toolbarHeight = (int)Math.Ceiling(ToolbarHeight * scaling);
        int gap = (int)Math.Ceiling(ToolbarGapPixels * scaling);
        int insideMargin = (int)Math.Ceiling(InsideToolbarMargin * scaling);

        int frameTop = _regionRectangle.Top - BorderPixels;
        int frameBottom = _regionRectangle.Bottom + BorderPixels;
        bool fitsBelow = frameBottom + gap + toolbarHeight <= work.Bottom;
        bool fitsAbove = frameTop - gap - toolbarHeight >= work.Y;

        int y;
        if (fitsBelow)
        {
            y = frameBottom + gap;
        }
        else if (fitsAbove)
        {
            y = frameTop - gap - toolbarHeight;
        }
        else
        {
            // Keep the toolbar visible inside the top of the screen/region when recording full screen
            // or a tall region that leaves no room outside, instead of hiding it off the bottom edge.
            y = Math.Max(_regionRectangle.Top, work.Y) + insideMargin;
        }

        int visibleLeft = Math.Max(_regionRectangle.Left, work.X);
        int visibleRight = Math.Min(_regionRectangle.Right, work.Right);
        if (visibleRight <= visibleLeft)
        {
            visibleLeft = work.X;
            visibleRight = work.Right;
        }

        int x = visibleLeft + (visibleRight - visibleLeft - toolbarWidth) / 2;
        return ClampPointToRect(new PixelPoint(x, y), work, toolbarWidth, toolbarHeight);
    }

    private void ClampToScreen()
    {
        if (_disposed || _closed || _adjustingPosition || _isDraggingToolbar || !IsVisible)
        {
            return;
        }

        double currentScaling = Math.Max(0.5, GetScreenScaling(Position));
        int estimatedWidth = (int)Math.Ceiling(DisplayedToolbarWidth * currentScaling);
        int estimatedHeight = (int)Math.Ceiling(ToolbarHeight * currentScaling);
        PixelRect currentBounds = new(Position, new PixelSize(estimatedWidth, estimatedHeight));

        Avalonia.Platform.Screen? screen = GetScreenForBounds(currentBounds);
        if (screen == null)
        {
            return;
        }

        // Clamp against full monitor bounds so the user can also drag the toolbar over the taskbar.
        PixelRect bounds = screen.Bounds;
        double scaling = Math.Max(0.5, screen.Scaling);
        int width = (int)Math.Ceiling(DisplayedToolbarWidth * scaling);
        int height = (int)Math.Ceiling(ToolbarHeight * scaling);

        PixelPoint clamped = ClampPointToRect(Position, bounds, width, height);
        if (clamped != Position)
        {
            _adjustingPosition = true;
            try
            {
                Position = clamped;
            }
            finally
            {
                _adjustingPosition = false;
            }
        }
    }

    private Avalonia.Platform.Screen? GetScreenForBounds(PixelRect bounds)
    {
        PixelPoint center = new(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        return Screens.ScreenFromBounds(bounds)
            ?? Screens.ScreenFromPoint(center)
            ?? Screens.ScreenFromPoint(bounds.TopLeft)
            ?? FindNearestScreen(center)
            ?? Screens.Primary;
    }

    private Avalonia.Platform.Screen? FindNearestScreen(PixelPoint point)
    {
        Avalonia.Platform.Screen? nearest = null;
        double bestDistance = double.MaxValue;

        foreach (Avalonia.Platform.Screen screen in Screens.All)
        {
            PixelRect area = screen.Bounds;
            int dx = Math.Max(0, Math.Max(area.X - point.X, point.X - area.Right));
            int dy = Math.Max(0, Math.Max(area.Y - point.Y, point.Y - area.Bottom));
            double distance = (double)dx * dx + (double)dy * dy;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                nearest = screen;
            }
        }

        return nearest;
    }

    private static PixelPoint ClampPointToRect(PixelPoint point, PixelRect bounds, int width, int height)
    {
        int maxX = Math.Max(bounds.X, bounds.Right - width);
        int maxY = Math.Max(bounds.Y, bounds.Bottom - height);
        return new PixelPoint(
            Math.Clamp(point.X, bounds.X, maxX),
            Math.Clamp(point.Y, bounds.Y, maxY));
    }

    private double GetScreenScaling(PixelPoint point)
    {
        return Screens.ScreenFromPoint(point)?.Scaling ?? Screens.Primary?.Scaling ?? 1;
    }

    // Mark the toolbar as a tool window before it is first shown, and keep the style whenever Avalonia rewrites it.
    // Tools such as MicaForEveryone put a system backdrop on new windows as they appear unless they are tool windows.
    private void ApplyToolWindowStyle()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Win32Properties.AddWindowStylesCallback(this, (style, exStyle) => (style, exStyle | (uint)WindowStyles.WS_EX_TOOLWINDOW));

        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero)
        {
            WindowInfo info = new(handle);
            info.ExStyle |= WindowStyles.WS_EX_TOOLWINDOW;
        }
    }

    private void ApplyCaptureExclusion()
    {
        if (!OperatingSystem.IsWindows() || !ExcludeFromCapture)
        {
            return;
        }

        IntPtr handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle != IntPtr.Zero && !NativeMethods.SetWindowDisplayAffinity(handle, 0x11)) // WDA_EXCLUDEFROMCAPTURE
        {
            DebugHelper.WriteLine("Could not exclude the recording controls from capture. Win32 error: {0}", Marshal.GetLastWin32Error());
        }
    }

    private void ShowRegionWindow()
    {
        if (_closed || _disposed || !_regionRectangle.IsValid())
        {
            return;
        }

        if (_regionWindow == null)
        {
            _regionWindow = new ScrollingCaptureRegionWindow(_regionRectangle)
            {
                Title = Title,
                ExcludeFromCapture = ExcludeFromCapture,
                AccentBrush = _regionAccentBrush
            };
        }
        else
        {
            _regionWindow.AccentBrush = _regionAccentBrush;
        }

        if (!_regionWindow.IsVisible)
        {
            _regionWindow.Show();
        }

        SyncRegionWindowOrder();
    }

    private void SyncRegionWindowOrder()
    {
        if (!OperatingSystem.IsWindows() || _regionWindow == null)
        {
            return;
        }

        IntPtr toolbarHandle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        IntPtr regionHandle = _regionWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (toolbarHandle != IntPtr.Zero && regionHandle != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(regionHandle, toolbarHandle, 0, 0, 0, 0,
                SetWindowPosFlags.SWP_NOMOVE | SetWindowPosFlags.SWP_NOSIZE | SetWindowPosFlags.SWP_NOACTIVATE);
        }
    }

    private void CloseRegionWindow()
    {
        if (_regionWindow != null)
        {
            _regionWindow.Close();
            _regionWindow = null;
        }
    }

    private void OnDragHandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control control ||
            !e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            return;
        }

        _isDraggingToolbar = true;
        try
        {
            BeginMoveDrag(e);
        }
        finally
        {
            _isDraggingToolbar = false;
        }

        ClampToScreen();
        e.Handled = true;
    }

    private void OnTrayIconMouseClick(object? sender, EventArgs e) => RunOnUIThread(StartStopRecording);

    private void SetRecordingAccent(IBrush brush)
    {
        _regionAccentBrush = brush;
        if (_regionWindow != null)
        {
            _regionWindow.AccentBrush = brush;
        }
        StatusIndicator.Background = brush;
    }

    private void SetTrayMenuEnabled(bool enabled)
    {
        foreach (NativeMenuItem item in _trayMenu.Items)
            item.IsEnabled = enabled && (!ReferenceEquals(item, _trayRestartItem) || Status is ScreenRecordingStatus.Recording or ScreenRecordingStatus.Paused);
    }

    private void SetTrayText(string text) => _trayIcon.ToolTipText = text.Truncate(63);

    private void SetTrayIcon(byte[] icon)
    {
        using MemoryStream stream = new(icon, false);
        _trayIcon.Icon = new WindowIcon(stream);
    }

    private void SetTrayMenuIcon(NativeMenuItem item, string icon)
    {
        DrawingColor color = ThemeManager.IsDarkTheme ? DrawingColor.White : DrawingColor.Black;
        string cacheKey = $"{icon}:{color.ToArgb()}";
        if (_trayMenuIconKeys.TryGetValue(item, out string? existing) && existing == cacheKey) return;
        using SKBitmap bitmap = TrayIconImage.CreateImage(icon, color);
        using MemoryStream stream = bitmap.GetStream();
        AvaloniaBitmap replacement = new(stream);
        AvaloniaBitmap? previous = item.Icon as AvaloniaBitmap;
        item.Icon = replacement;
        _trayMenuIconKeys[item] = cacheKey;
        previous?.Dispose();
    }

    private void RefreshTrayMenuIcons()
    {
        bool waitingOrPaused = Status is ScreenRecordingStatus.Waiting or ScreenRecordingStatus.Paused;
        SetTrayMenuIcon(_trayStartItem,
            Status is ScreenRecordingStatus.Working or ScreenRecordingStatus.Recording or ScreenRecordingStatus.Paused
                ? AppIcons.Stop
                : AppIcons.CirclePlay);
        SetTrayMenuIcon(_trayPauseItem, waitingOrPaused ? AppIcons.Play : AppIcons.Pause);
        SetTrayMenuIcon(_trayRestartItem, AppIcons.Reset);
        SetTrayMenuIcon(_trayAbortItem, AppIcons.Close);
    }

    private void DisposeTrayMenuIcons()
    {
        foreach (NativeMenuItem item in _trayMenu.Items)
        {
            (item.Icon as IDisposable)?.Dispose();
            item.Icon = null;
        }
        _trayMenuIconKeys.Clear();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        CloseRegionWindow();

        if (Status is not (ScreenRecordingStatus.Stopped or ScreenRecordingStatus.Aborted))
        {
            AbortRecording();
        }

        Dispose();
    }

    private static void RunOnUIThread(Action action)
    {
        Dispatcher.UIThread.Post(action);
    }
}
