using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RimWise.Desktop.Services;

/// <summary>Plays only the selected detail image; unloading the image stops its timer and resets to frame one.</summary>
public static class GifPreviewBehavior
{
    public static readonly DependencyProperty AnimationProperty = DependencyProperty.RegisterAttached(
        "Animation", typeof(ModPreview), typeof(GifPreviewBehavior), new PropertyMetadata(null, Changed));

    public static void SetAnimation(DependencyObject element, ModPreview? value) => element.SetValue(AnimationProperty, value);
    public static ModPreview? GetAnimation(DependencyObject element) => (ModPreview?)element.GetValue(AnimationProperty);

    private static void Changed(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not Image image) return;
        if (args.OldValue is not null)
        {
            image.Loaded -= Loaded;
            image.Unloaded -= Unloaded;
            image.IsVisibleChanged -= VisibleChanged;
            Stop(image);
        }
        if (args.NewValue is ModPreview preview)
        {
            image.SetCurrentValue(Image.SourceProperty, preview.FirstFrame);
            image.Loaded += Loaded;
            image.Unloaded += Unloaded;
            image.IsVisibleChanged += VisibleChanged;
            if (image.IsLoaded) Start(image);
        }
        else image.SetCurrentValue(Image.SourceProperty, null);
    }

    private static void Loaded(object sender, RoutedEventArgs args)
    {
        if (sender is Image image) Start(image);
    }

    private static void Unloaded(object sender, RoutedEventArgs args)
    {
        if (sender is Image image) Stop(image);
    }

    private static void VisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not Image image) return;
        if (image.IsVisible) Start(image);
        else Stop(image);
    }

    private static void Start(Image image)
    {
        Stop(image);
        var preview = GetAnimation(image);
        if (!image.IsLoaded || !image.IsVisible || preview is not { Frames.Count: > 1 }) return;
        var timer = new DispatcherTimer(DispatcherPriority.Background, image.Dispatcher);
        image.SetValue(TimerProperty, timer);
        timer.Tick += (_, _) =>
        {
            var current = GetAnimation(image);
            if (!image.IsLoaded || !image.IsVisible || current is null || current.Frames.Count < 2)
            {
                Stop(image);
                return;
            }
            var index = (int)image.GetValue(FrameIndexProperty);
            index = (index + 1) % current.Frames.Count;
            image.SetValue(FrameIndexProperty, index);
            image.SetCurrentValue(Image.SourceProperty, current.Frames[index]);
            timer.Interval = current.Delays[index];
        };
        image.SetValue(FrameIndexProperty, 0);
        timer.Interval = preview.Delays[0];
        timer.Start();
    }

    private static void Stop(Image image)
    {
        if (image.GetValue(TimerProperty) is DispatcherTimer timer)
        {
            timer.Stop();
            image.ClearValue(TimerProperty);
        }
        image.SetValue(FrameIndexProperty, 0);
        if (GetAnimation(image) is { } preview)
            image.SetCurrentValue(Image.SourceProperty, preview.FirstFrame);
    }

    private static readonly DependencyProperty TimerProperty = DependencyProperty.RegisterAttached(
        "Timer", typeof(DispatcherTimer), typeof(GifPreviewBehavior));
    private static readonly DependencyProperty FrameIndexProperty = DependencyProperty.RegisterAttached(
        "FrameIndex", typeof(int), typeof(GifPreviewBehavior), new PropertyMetadata(0));
}
