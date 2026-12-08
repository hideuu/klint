using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace PCAssistant.Controls;

public enum BrainState
{
    Idle,
    Typing,
    Thinking,
    Scanning,
    AwaitingConfirmation,
    Executing,
    Success,
    Error
}

public partial class BrainCore : UserControl
{
    public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
        nameof(State), typeof(BrainState), typeof(BrainCore),
        new PropertyMetadata(BrainState.Idle, (owner, _) => ((BrainCore)owner).UpdateState()));

    public static readonly DependencyProperty ReduceMotionProperty = DependencyProperty.Register(
        nameof(ReduceMotion), typeof(bool), typeof(BrainCore),
        new PropertyMetadata(false, (owner, _) => ((BrainCore)owner).UpdateMotion()));

    public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
        nameof(Progress), typeof(double?), typeof(BrainCore),
        new PropertyMetadata(null, (owner, _) => ((BrainCore)owner).UpdateProgress()));

    public static readonly DependencyProperty ProgressTextProperty = DependencyProperty.Register(
        nameof(ProgressText), typeof(string), typeof(BrainCore),
        new PropertyMetadata(null, (owner, _) => ((BrainCore)owner).UpdateProgress()));

    private Window? hostWindow;
    private Storyboard? motion;

    public BrainCore()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => UpdateMotion();
        UpdateState();
    }

    public BrainState State
    {
        get => (BrainState)GetValue(StateProperty);
        set => SetValue(StateProperty, value);
    }

    public bool ReduceMotion
    {
        get => (bool)GetValue(ReduceMotionProperty);
        set => SetValue(ReduceMotionProperty, value);
    }

    // A value from 0 to 1 for determinate progress. Null represents an unknown total.
    public double? Progress
    {
        get => (double?)GetValue(ProgressProperty);
        set => SetValue(ProgressProperty, value);
    }

    public string? ProgressText
    {
        get => (string?)GetValue(ProgressTextProperty);
        set => SetValue(ProgressTextProperty, value);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        hostWindow = Window.GetWindow(this);
        if (hostWindow is not null)
        {
            hostWindow.Activated += OnWindowChanged;
            hostWindow.Deactivated += OnWindowChanged;
            hostWindow.StateChanged += OnWindowChanged;
        }

        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        UpdateMotion();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (hostWindow is not null)
        {
            hostWindow.Activated -= OnWindowChanged;
            hostWindow.Deactivated -= OnWindowChanged;
            hostWindow.StateChanged -= OnWindowChanged;
            hostWindow = null;
        }

        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        StopMotion();
    }

    private void OnThemeChanged() => UpdateState();

    private void OnWindowChanged(object? sender, EventArgs e) => UpdateMotion();

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.ClientAreaAnimation))
            Dispatcher.InvokeAsync(UpdateMotion);
    }

    private void UpdateState()
    {
        StopMotion();
        var terracotta = ThemeManager.IsLight ? Color.FromRgb(196, 85, 45) : Color.FromRgb(209, 97, 55);
        var (caption, accent, glow) = State switch
        {
            BrainState.Typing => ("TYPING", terracotta, 0.16),
            BrainState.Thinking => ("THINKING", terracotta, 0.24),
            BrainState.Scanning => ("SCANNING", terracotta, 0.22),
            BrainState.AwaitingConfirmation => ("AWAITING CONFIRMATION", Color.FromRgb(208, 107, 67), 0.24),
            BrainState.Executing => ("EXECUTING", terracotta, 0.24),
            BrainState.Success => ("COMPLETED", ThemeManager.IsLight ? Color.FromRgb(74, 124, 89) : Color.FromRgb(173, 200, 143), 0.20),
            BrainState.Error => ("ERROR", Color.FromRgb(208, 72, 62), 0.22),
            _ => ("READY", terracotta, 0.14)
        };

        StateLabel.Text = caption;
        var brush = new SolidColorBrush(accent);
        brush.Freeze();
        OuterRing.Stroke = brush;
        ProgressArc.Stroke = brush;
        Core.Stroke = new SolidColorBrush(Color.FromArgb(65, accent.R, accent.G, accent.B));
        CoreDot.Stroke = brush;
        ActiveDot.Fill = brush;
        CoreCenter.Color = Color.FromArgb(72, accent.R, accent.G, accent.B);
        CoreRim.Color = Color.FromArgb(10, accent.R, accent.G, accent.B);
        CoreGlow.Color = accent;
        CoreGlow.Opacity = glow;
        Radar.Fill = new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B));
        Radar.Stroke = new SolidColorBrush(Color.FromArgb(130, accent.R, accent.G, accent.B));
        Radar.Visibility = State == BrainState.Scanning ? Visibility.Visible : Visibility.Collapsed;

        UpdateProgress();
        UpdateMotion();
    }

    private void UpdateProgress()
    {
        var count = ProgressText;
        ProgressArc.Data = null;
        if ((State is BrainState.Executing or BrainState.Scanning) && Progress is double progress &&
            double.IsFinite(progress))
        {
            var fraction = Math.Clamp(progress, 0, 1);
            ProgressArc.Data = CreateProgressArc(fraction);
            count ??= fraction.ToString("P0");
        }

        DetailLabel.Text = count;
        DetailLabel.Visibility = string.IsNullOrWhiteSpace(count) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static Geometry? CreateProgressArc(double fraction)
    {
        const double center = 52;
        const double radius = 47;
        if (fraction <= 0)
            return null;
        if (fraction >= 1)
            return new EllipseGeometry(new Point(center, center), radius, radius);

        var angle = fraction * Math.Tau;
        var end = new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var context = arc.Open())
        {
            context.BeginFigure(new Point(center, center - radius), false, false);
            context.ArcTo(end, new Size(radius, radius), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
        }

        arc.Freeze();
        return arc;
    }

    private void UpdateMotion()
    {
        if (!IsLoaded || ReduceMotion || !SystemParameters.ClientAreaAnimation)
        {
            StopMotion();
            return;
        }

        if (!IsVisible || hostWindow is null || !hostWindow.IsActive || hostWindow.WindowState == WindowState.Minimized)
        {
            motion?.Pause(this);
            return;
        }

        if (motion is not null)
        {
            motion.Resume(this);
            return;
        }

        var storyboard = new Storyboard();
        Timeline.SetDesiredFrameRate(storyboard, 30);
        switch (State)
        {
            case BrainState.Idle:
                AddRotation(storyboard, OuterRotation, 360, 34);
                AddRotation(storyboard, InnerRotation, -360, 48);
                AddPulse(storyboard, 0.22, 2.5);
                break;
            case BrainState.Typing:
                AddRotation(storyboard, OuterRotation, 360, 18);
                break;
            case BrainState.Thinking:
                AddRotation(storyboard, OuterRotation, 360, 7);
                AddRotation(storyboard, InnerRotation, -360, 5.5);
                break;
            case BrainState.Scanning:
                AddRotation(storyboard, RadarRotation, 360, 4.5);
                break;
            case BrainState.AwaitingConfirmation:
                AddPulse(storyboard, 0.32, 1.5);
                break;
            case BrainState.Executing:
                AddRotation(storyboard, InnerRotation, 360, 6);
                break;
            case BrainState.Success:
                AddAnimation(storyboard, CoreGlow, DropShadowEffect.OpacityProperty, new DoubleAnimation
                {
                    From = 1,
                    To = CoreGlow.Opacity,
                    Duration = TimeSpan.FromSeconds(0.45)
                });
                break;
            case BrainState.Error:
                var shake = new DoubleAnimationUsingKeyFrames();
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(-3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(55))));
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(125))));
                shake.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220))));
                AddAnimation(storyboard, CoreOffset, TranslateTransform.XProperty, shake);
                AddAnimation(storyboard, CoreGlow, DropShadowEffect.OpacityProperty, new DoubleAnimation
                {
                    From = 1,
                    To = CoreGlow.Opacity,
                    Duration = TimeSpan.FromSeconds(0.35)
                });
                break;
        }

        if (storyboard.Children.Count == 0)
            return;

        motion = storyboard;
        motion.Begin(this, isControllable: true);
    }

    private void StopMotion()
    {
        motion?.Remove(this);
        motion = null;
    }

    private void AddPulse(Storyboard storyboard, double peak, double duration)
    {
        AddAnimation(storyboard, CoreGlow, DropShadowEffect.OpacityProperty, new DoubleAnimation
        {
            From = CoreGlow.Opacity,
            To = peak,
            Duration = TimeSpan.FromSeconds(duration),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        });
    }

    private static void AddRotation(Storyboard storyboard, RotateTransform transform, double angle, double duration)
    {
        AddAnimation(storyboard, transform, RotateTransform.AngleProperty, new DoubleAnimation
        {
            From = 0,
            To = angle,
            Duration = TimeSpan.FromSeconds(duration),
            RepeatBehavior = RepeatBehavior.Forever
        });
    }

    private static void AddAnimation(Storyboard storyboard, DependencyObject target,
        DependencyProperty property, AnimationTimeline animation)
    {
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, new PropertyPath(property));
        storyboard.Children.Add(animation);
    }
}
