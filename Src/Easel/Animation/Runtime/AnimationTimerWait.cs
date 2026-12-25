using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Easel.Animation.Runtime;

// 进程级高分辨率定时调度器：一条后台线程 + 最小堆，所有动画共用，到期条目交线程池执行。
// Windows 用高分辨率可等待定时器等待最早截止点；建不出来时退到 System.Threading.Timer。
internal sealed class AnimationTimerScheduler
{
    internal sealed class Entry
    {
        internal AnimationTimerWait Owner = null!;
        internal long Deadline;
        internal int HeapIndex = -1;
    }

    private static readonly Lazy<AnimationTimerScheduler?> LazyInstance = new(
        Create,
        LazyThreadSafetyMode.ExecutionAndPublication);

    internal static AnimationTimerScheduler? Instance => LazyInstance.Value;

    private const uint Infinite = 0xFFFFFFFF;

    private readonly object _gate = new();
    private readonly HighResolutionWaitableTimer _timer;
    private readonly AutoResetEvent _signal;
    private readonly IntPtr[] _handles;
    private Entry[] _heap = new Entry[16];
    private int _count;

    private AnimationTimerScheduler(HighResolutionWaitableTimer timer)
    {
        _timer = timer;
        _signal = new AutoResetEvent(false);
        _handles =
        [
            timer.SafeWaitHandle.DangerousGetHandle(),
            _signal.SafeWaitHandle.DangerousGetHandle(),
        ];
        var thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "Easel.AnimationTimer",
        };
        thread.Start();
    }

    private static AnimationTimerScheduler? Create()
    {
        HighResolutionWaitableTimer? timer;
        try
        {
            timer = HighResolutionWaitableTimer.TryCreate();
        }
        catch (Exception exception) when (
            exception is DllNotFoundException
                or EntryPointNotFoundException
                or PlatformNotSupportedException)
        {
            return null;
        }

        return timer is null ? null : new AnimationTimerScheduler(timer);
    }

    // 安排或改期一个条目；只有堆顶截止点变了才唤醒等待中的调度线程。
    internal void Schedule(Entry entry, long deadline)
    {
        bool headChanged;
        lock (_gate)
        {
            var oldHead = _count > 0 ? _heap[0].Deadline : long.MaxValue;
            InsertOrUpdate(entry, deadline);
            headChanged = _count > 0 && _heap[0].Deadline != oldHead;
        }

        if (headChanged) _signal.Set();
    }

    // 取消一个条目；已到期弹出（HeapIndex < 0）时是空操作。
    internal void Cancel(Entry entry)
    {
        bool headChanged;
        lock (_gate)
        {
            var oldHead = _count > 0 ? _heap[0].Deadline : long.MaxValue;
            Remove(entry);
            headChanged = _count == 0 || _heap[0].Deadline != oldHead;
        }

        if (headChanged) _signal.Set();
    }

    private void Loop()
    {
        var due = new Entry[16];
        while (true)
        {
            var dueCount = 0;
            bool hasEntries;
            long headDeadline = 0;
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                while (_count > 0 && _heap[0].Deadline <= now)
                {
                    var entry = RemoveRoot();
                    if (dueCount == due.Length) Array.Resize(ref due, due.Length * 2);
                    due[dueCount++] = entry;
                }

                hasEntries = _count > 0;
                if (hasEntries) headDeadline = _heap[0].Deadline;
            }

            for (var index = 0; index < dueCount; index++)
            {
                var owner = due[index].Owner;
                due[index] = null!;
                owner.OnSchedulerDue();
            }

            if (!hasEntries)
            {
                _signal.WaitOne();
                continue;
            }

            var remaining = headDeadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) continue;
            if (_timer.ArmTicks(remaining))
            {
                WaitForMultipleObjects(2, _handles, false, Infinite);
            }
            else
            {
                // 内核定时器偶发装配失败时不空转：退一小步再重排。
                Thread.Sleep(1);
            }
        }
    }

    private void InsertOrUpdate(Entry entry, long deadline)
    {
        if (entry.HeapIndex >= 0)
        {
            entry.Deadline = deadline;
            SiftUp(entry.HeapIndex);
            SiftDown(entry.HeapIndex);
            return;
        }

        if (_count == _heap.Length) Array.Resize(ref _heap, _heap.Length * 2);
        var index = _count++;
        _heap[index] = entry;
        entry.HeapIndex = index;
        entry.Deadline = deadline;
        SiftUp(index);
    }

    private void Remove(Entry entry)
    {
        var index = entry.HeapIndex;
        if (index < 0) return;

        entry.HeapIndex = -1;
        _count--;
        if (index == _count)
        {
            _heap[index] = null!;
            return;
        }

        var moved = _heap[_count];
        _heap[index] = moved;
        moved.HeapIndex = index;
        _heap[_count] = null!;
        SiftUp(index);
        SiftDown(index);
    }

    private Entry RemoveRoot()
    {
        var root = _heap[0];
        root.HeapIndex = -1;
        _count--;
        if (_count == 0)
        {
            _heap[0] = null!;
            return root;
        }

        var moved = _heap[_count];
        _heap[0] = moved;
        moved.HeapIndex = 0;
        _heap[_count] = null!;
        SiftDown(0);
        return root;
    }

    private void SiftUp(int index)
    {
        var entry = _heap[index];
        while (index > 0)
        {
            var parentIndex = (index - 1) >> 1;
            var parent = _heap[parentIndex];
            if (parent.Deadline <= entry.Deadline) break;
            _heap[index] = parent;
            parent.HeapIndex = index;
            index = parentIndex;
        }

        _heap[index] = entry;
        entry.HeapIndex = index;
    }

    private void SiftDown(int index)
    {
        var entry = _heap[index];
        var count = _count;
        while (true)
        {
            var left = (index * 2) + 1;
            if (left >= count) break;

            var right = left + 1;
            var childIndex = right < count && _heap[right].Deadline < _heap[left].Deadline ? right : left;
            var child = _heap[childIndex];
            if (child.Deadline >= entry.Deadline) break;

            _heap[index] = child;
            child.HeapIndex = index;
            index = childIndex;
        }

        _heap[index] = entry;
        entry.HeapIndex = index;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(
        uint nCount,
        IntPtr[] lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds);
}

// Windows 10 1803+ 的高分辨率可等待定时器：不抬高系统全局时钟粒度，唤醒精度不受默认 ~15.6ms tick 约束。
internal sealed class HighResolutionWaitableTimer : WaitHandle
{
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;

    private HighResolutionWaitableTimer(IntPtr handle)
    {
        SafeWaitHandle = new SafeWaitHandle(handle, ownsHandle: true);
    }

    internal static HighResolutionWaitableTimer? TryCreate()
    {
        var handle = CreateWaitableTimerExW(
            IntPtr.Zero,
            IntPtr.Zero,
            CreateWaitableTimerHighResolution,
            TimerAllAccess);
        return handle == IntPtr.Zero ? null : new HighResolutionWaitableTimer(handle);
    }

    // 从调用时刻起等待 Stopwatch ticks 时长；成功返回 true，调用方随后 WaitOne。
    internal bool ArmTicks(long ticks)
    {
        if (SafeWaitHandle.IsClosed) return false;

        var spanTicks = (long)(ticks * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency);
        if (spanTicks <= 0) spanTicks = 1;
        var due = -spanTicks;
        return SetWaitableTimer(
            SafeWaitHandle.DangerousGetHandle(),
            ref due,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            false);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        IntPtr lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(
        IntPtr hTimer,
        ref long lpDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);
}

// 一条动画复用一个等待对象：一次只装一个绝对截止点，到期把续体投到线程池。
// 取消/释放会清掉续体并摘掉堆条目，排队中的工作项不再持有动画对象。
internal sealed class AnimationTimerWait : IDisposable
#if NET6_0_OR_GREATER
    , System.Threading.IThreadPoolWorkItem
#endif
{
    private readonly AnimationTimerScheduler? _scheduler;
    private readonly AnimationTimerScheduler.Entry? _entry;
    private readonly System.Threading.Timer? _fallbackTimer;
    private readonly WaitCallback _dispatch;
    private Action? _continuation;
    private volatile bool _disposed;

    internal AnimationTimerWait() : this(AnimationTimerScheduler.Instance)
    {
    }

    internal AnimationTimerWait(AnimationTimerScheduler? scheduler)
    {
        _scheduler = scheduler;
        _dispatch = Execute;
        if (_scheduler is not null)
        {
            _entry = new AnimationTimerScheduler.Entry { Owner = this };
        }
        else
        {
            _fallbackTimer = new System.Threading.Timer(
                static state => ((AnimationTimerWait)state!).Fire(),
                this,
                Timeout.Infinite,
                Timeout.Infinite);
        }
    }

    // 是否有高分辨率调度器可用；测试据此区分粗粒度宿主。
    internal bool UsesHighResolutionScheduler => _scheduler is not null;

    // 安排到绝对 Stopwatch 时间戳；同一时间只有一个续体。
    internal void Schedule(Action continuation, long deadline)
    {
        if (continuation is null) throw new ArgumentNullException(nameof(continuation));
        if (_disposed) return;

        Volatile.Write(ref _continuation, continuation);
        if (_scheduler is not null)
        {
            _scheduler.Schedule(_entry!, deadline);
            if (_disposed) Interlocked.Exchange(ref _continuation, null);
            return;
        }

        var remaining = deadline - Stopwatch.GetTimestamp();
        if (remaining <= 0)
        {
            Fire();
            return;
        }

        var milliseconds = Math.Max(1L, (long)Math.Ceiling(remaining * 1000.0 / Stopwatch.Frequency));
        _fallbackTimer!.Change(milliseconds, Timeout.Infinite);
        if (_disposed) Interlocked.Exchange(ref _continuation, null);
    }

    internal void CancelPending()
    {
        if (_disposed) return;

        _scheduler?.Cancel(_entry!);
        _fallbackTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        Interlocked.Exchange(ref _continuation, null);
    }

    // 调度线程只负责排队，续体在线程池上跑；工作项只引用等待对象，取消后续体为空。
    internal void OnSchedulerDue()
    {
        if (_disposed) return;
        if (Volatile.Read(ref _continuation) is null) return;
#if NET6_0_OR_GREATER
        // 直接排队实现 IThreadPoolWorkItem 的等待对象，不再为每帧创建 WaitCallback 工作项。
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
#else
        ThreadPool.UnsafeQueueUserWorkItem(_dispatch, this);
#endif
    }

    private void ExecuteCore()
    {
        if (_disposed) return;
        Interlocked.Exchange(ref _continuation, null)?.Invoke();
    }

    private void Execute(object? state) => ExecuteCore();

#if NET6_0_OR_GREATER
    void System.Threading.IThreadPoolWorkItem.Execute() => ExecuteCore();
#endif

    private void Fire()
    {
        if (_disposed) return;
        _scheduler?.Cancel(_entry!);
        _fallbackTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        Interlocked.Exchange(ref _continuation, null)?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _scheduler?.Cancel(_entry!);
        _fallbackTimer?.Dispose();
        Interlocked.Exchange(ref _continuation, null);
    }
}
