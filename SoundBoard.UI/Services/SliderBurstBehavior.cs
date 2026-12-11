using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SoundBoard.UI.Controls;
using System;

namespace SoundBoard.UI.Services;

/// <summary>
/// View-side glue that detects slider drag start/end and forwards the
/// burst to an <see cref="EditPersistence"/> instance. Subscribed once per
/// editor view at construction; pulls the live persistence ref via the
/// <paramref name="getPersistence"/> callback so a DataContext swap is
/// picked up automatically.
///
/// We listen at the root control with the Tunnel strategy for
/// <c>PointerPressed</c>, and end the burst on <c>PointerReleased</c>,
/// <c>Thumb.DragCompleted</c>, or <c>PointerCaptureLost</c> on the captured
/// element (since <c>PointerCaptureLostEvent</c> is <c>RoutingStrategies.Direct</c>
/// in Avalonia 12 and does not tunnel/bubble to ancestors). Covers both
/// <see cref="Slider"/> and <see cref="RangeSlider"/>.
/// </summary>
public static class SliderBurstBehavior
{
    public static void Attach(Control root, Func<EditPersistence?> getPersistence)
    {
        bool inBurst = false;
        InputElement? capturedTarget = null;

        void OnCapturedTargetLost(object? sender, PointerCaptureLostEventArgs e)
        {
            EndIfActive();
        }

        void EndIfActive()
        {
            if (capturedTarget != null)
            {
                capturedTarget.PointerCaptureLost -= OnCapturedTargetLost;
                capturedTarget = null;
            }
            if (inBurst)
            {
                inBurst = false;
                getPersistence()?.EndBurst();
            }
        }

        root.AddHandler(InputElement.PointerPressedEvent, (s, e) =>
        {
            if (IsInsideSlider(e.Source) && !inBurst)
            {
                inBurst = true;
                getPersistence()?.BeginBurst();
            }
        }, RoutingStrategies.Tunnel);

        root.AddHandler(InputElement.PointerPressedEvent, (s, e) =>
        {
            if (!inBurst) return;
            if (e.Pointer.Captured is InputElement target && !ReferenceEquals(target, capturedTarget))
            {
                if (capturedTarget != null)
                    capturedTarget.PointerCaptureLost -= OnCapturedTargetLost;
                capturedTarget = target;
                capturedTarget.PointerCaptureLost += OnCapturedTargetLost;
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        root.AddHandler(InputElement.PointerReleasedEvent, (s, e) =>
        {
            if (inBurst) EndIfActive();
        }, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);

        root.AddHandler(Thumb.DragCompletedEvent, (s, e) =>
        {
            if (inBurst) EndIfActive();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static bool IsInsideSlider(object? source)
    {
        if (source is not Visual v) return false;
        return v is Slider
            || v is RangeSlider
            || v.FindAncestorOfType<Slider>() != null
            || v.FindAncestorOfType<RangeSlider>() != null;
    }
}
