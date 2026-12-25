using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using Easel.Animation.Runtime;
using Easel.Visuals;
using VC = Easel.Visuals.Controls;

namespace Easel.Test;

/// <summary>
/// Animation teardown and frame timing: disposing a tree must not restart implicit transitions on its template
/// parts, canceling a wait must drop its continuation, and the shared scheduler must hold a 120Hz cadence.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class AnimationSchedulingTests
{
    [TestMethod]
    public void DisposedControlTree_StopsTemplateTransitionsAndIsCollectible()
    {
        var weakCombo = CreateRenderAndDisposeComboBox();
        ForceFullCollection();
        Assert.IsFalse(weakCombo.IsAlive, "a disposed control must not be retained by a teardown transition");
    }

    [TestMethod]
    public void DisposedElement_ReleasesItsRunningTransitionWithoutWaitingForDuration()
    {
        var weak = CreateRunningTransitionAndDispose();
        ForceFullCollection();
        Assert.IsFalse(weak.IsAlive, "the stopped transition must not keep the disposed element alive");
    }

    [TestMethod]
    public void AnimationTimerWait_CancelDropsTheContinuation()
    {
        var weak = ArmAndCancel();
        ForceFullCollection();
        Assert.IsFalse(weak.IsAlive, "a canceled wait must not retain its continuation closure");
    }

    [TestMethod]
    public void AnimationTimerWait_At120Hz_HoldsCadenceAndBoundedJitter()
    {
        using var wait = new AnimationTimerWait();
        if (!wait.UsesHighResolutionScheduler)
        {
            // 无高分辨率定时器的宿主只验证回退路径能触发一次。
            var fired = false;
            wait.Schedule(() => fired = true, Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 100));
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!fired && DateTime.UtcNow < deadline) Thread.Sleep(5);
            Assert.IsTrue(fired, "the fallback timer fires");
            return;
        }

        const int samples = 90;
        var interval = TimeSpan.FromMilliseconds(1000d / 120d);
        var ticks = (long)Math.Round(interval.TotalMilliseconds * Stopwatch.Frequency / 1000d);
        var timestamps = new List<long>(samples);
        using var done = new ManualResetEventSlim(false);

        void Step()
        {
            timestamps.Add(Stopwatch.GetTimestamp());
            if (timestamps.Count >= samples)
            {
                done.Set();
                return;
            }

            wait.Schedule(Step, Stopwatch.GetTimestamp() + ticks);
        }

        wait.Schedule(Step, Stopwatch.GetTimestamp() + ticks);
        Assert.IsTrue(done.Wait(TimeSpan.FromSeconds(10)), "the 120Hz wait loop completes");

        var intervals = new List<double>(samples - 3);
        for (var index = 3; index < timestamps.Count; index++)
        {
            intervals.Add((timestamps[index] - timestamps[index - 1]) * 1000d / Stopwatch.Frequency);
        }

        intervals.Sort();
        var target = interval.TotalMilliseconds;
        var mean = intervals.Average();
        var p50 = intervals[intervals.Count / 2];
        var p95 = intervals[Math.Min(intervals.Count - 1, (int)Math.Ceiling(intervals.Count * 0.95) - 1)];
        var min = intervals[0];
        Assert.IsTrue(
            mean >= target - 0.5 && mean <= target + 0.8,
            $"mean interval should track {target:F2}ms, was {mean:F2}ms");
        Assert.IsTrue(p50 <= target + 2.0, $"median interval was {p50:F2}ms");
        Assert.IsTrue(p95 <= target + 3.5, $"p95 interval should stay under {target + 3.5:F2}ms, was {p95:F2}ms");
        Assert.IsTrue(min >= target - 1.5, $"a wait woke early at {min:F2}ms");
    }


    [TestMethod]
    public void AnimationTimerWait_UsesTheInterfaceWorkItemDispatchOnModernRuntimes()
    {
#if NET8_0_OR_GREATER
        using var wait = new AnimationTimerWait();
        Assert.IsTrue(
            wait is System.Threading.IThreadPoolWorkItem,
            "modern runtimes queue the wait itself instead of allocating a WaitCallback work item each frame");
#endif
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference CreateRenderAndDisposeComboBox()
    {
        var host = new VisualHost { Size = new Size(400, 300), DpiScaleOverride = 1f };
        var root = new VC.StackPanel();
        var combo = new VC.ComboBox { Width = 160, ItemsSource = new[] { "A", "B", "C" } };
        root.Add(combo);
        host.Root = root;
        using (var bitmap = new Bitmap(400, 300, PixelFormat.Format32bppPArgb))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            host.RenderTo(graphics, new Size(400, 300));
        }

        var templateRoot = combo.TemplateRoot!;
        var parts = new List<VisualElement>();
        Collect(templateRoot, parts);
        Assert.IsTrue(parts.Count > 1, "the default ComboBox template produces parts");

        var weakCombo = new WeakReference(combo);
        host.Dispose();
        foreach (var part in parts)
        {
            Assert.IsFalse(VisualTransition.HasActive(part), $"part {part.Name} must not animate after disposal");
        }

        return weakCombo;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference CreateRunningTransitionAndDispose()
    {
        var border = new VC.Border { Opacity = 0d };
        border.Transitions.Add(new Transition
        {
            Property = VisualElement.OpacityProperty,
            Duration = TimeSpan.FromSeconds(5),
        });
        border.Opacity = 1d;
        Assert.IsTrue(VisualTransition.HasActive(border), "the transition is active before disposal");

        var weak = new WeakReference(border);
        border.Dispose();
        Assert.IsFalse(VisualTransition.HasActive(border), "disposal stops the transition immediately");
        return weak;
    }
    private static WeakReference ArmAndCancel()
    {
        var payload = new object();
        var weak = new WeakReference(payload);
        var wait = new AnimationTimerWait();
        wait.Schedule(
            () => GC.KeepAlive(payload),
            Stopwatch.GetTimestamp() + Stopwatch.Frequency);
        wait.CancelPending();
        wait.Dispose();
        return weak;
    }

    private static void Collect(VisualElement root, List<VisualElement> sink)
    {
        sink.Add(root);
        foreach (var child in root.Children)
        {
            if (child is VisualElement element)
            {
                Collect(element, sink);
            }
        }
    }

    private static void ForceFullCollection()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }
}
