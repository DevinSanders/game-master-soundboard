using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using SoundBoard.UI.Controls;
using SoundBoard.UI.Services;
using System;

namespace SoundBoard.Tests.UI;

/// <summary>
/// Regression tests for <see cref="SliderBurstBehavior"/>: Avalonia 12's
/// <c>PointerCaptureLostEvent</c> uses <c>RoutingStrategies.Direct</c>, so a
/// tunnel listener on the root never fired when a slider released capture,
/// wedging <see cref="EditPersistence"/> permanently in burst mode.
/// </summary>
public class SliderBurstBehaviorTests
{
    private static IPointer GetPointer() =>
        new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);

    private static PointerPressedEventArgs MakePress(Interactive target, IPointer pointer) =>
        new(
            target,
            pointer,
            (Visual)target,
            new Point(10, 10),
            (ulong)DateTime.UtcNow.Ticks,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed),
            KeyModifiers.None);

    private static PointerReleasedEventArgs MakeRelease(Interactive target, IPointer pointer) =>
        new(
            target,
            pointer,
            (Visual)target,
            new Point(10, 10),
            (ulong)DateTime.UtcNow.Ticks,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased),
            KeyModifiers.None,
            MouseButton.Left);

    [AvaloniaFact]
    public void Slider_PressThenRelease_HoldsDuringDragAndFlushesOnRelease()
    {
        var persistence = new EditPersistence();
        var slider = new Slider { Minimum = 0, Maximum = 10, Width = 200 };
        var root = new StackPanel();
        root.Children.Add(slider);

        var window = new Window { Content = root, Width = 300, Height = 200 };
        SliderBurstBehavior.Attach(root, () => persistence);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        int saveCalls = 0;
        var pointer = GetPointer();

        slider.RaiseEvent(MakePress(slider, pointer));
        persistence.Schedule("fade-in", () => saveCalls++);

        Thread.Sleep(400); // > PersistDebounce (300 ms)
        saveCalls.Should().Be(0, "burst must hold saves while the slider is pressed");

        slider.RaiseEvent(MakeRelease(slider, pointer));
        saveCalls.Should().Be(1, "releasing the slider must end the burst and flush immediately");
    }

    [AvaloniaFact]
    public void Slider_CaptureLostOnCapturedTarget_EndsBurstAndFlushes()
    {
        var persistence = new EditPersistence();
        var slider = new Slider { Minimum = 0, Maximum = 10, Width = 200 };
        var root = new StackPanel();
        root.Children.Add(slider);

        var window = new Window { Content = root, Width = 300, Height = 200 };
        SliderBurstBehavior.Attach(root, () => persistence);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        int saveCalls = 0;
        var pointer = GetPointer();
        pointer.Capture(slider);

        slider.RaiseEvent(MakePress(slider, pointer));
        persistence.Schedule("fade-out", () => saveCalls++);
        saveCalls.Should().Be(0);

        slider.RaiseEvent(new PointerCaptureLostEventArgs(slider, pointer));
        saveCalls.Should().Be(1, "direct PointerCaptureLost on the captured slider must end the burst");
    }

    [AvaloniaFact]
    public void RangeSlider_PressThenRelease_HoldsDuringDragAndFlushesOnRelease()
    {
        var persistence = new EditPersistence();
        var rangeSlider = new RangeSlider { Minimum = 0, Maximum = 100, StartValue = 10, EndValue = 90, Width = 200 };
        var root = new StackPanel();
        root.Children.Add(rangeSlider);

        var window = new Window { Content = root, Width = 300, Height = 200 };
        SliderBurstBehavior.Attach(root, () => persistence);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        int saveCalls = 0;
        var pointer = GetPointer();

        rangeSlider.RaiseEvent(MakePress(rangeSlider, pointer));
        persistence.Schedule("range", () => saveCalls++);
        saveCalls.Should().Be(0, "RangeSlider press must begin a burst");

        rangeSlider.RaiseEvent(MakeRelease(rangeSlider, pointer));
        saveCalls.Should().Be(1, "RangeSlider release must end the burst and flush");
    }
}
