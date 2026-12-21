using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Threading;
using iLearn.Models;

namespace iLearn.Downloads;

public sealed class DownloadQueueService
{
    private readonly IDownloadEngine _engine;
    private readonly AppConfig _appConfig;
    private readonly Channel<QueuedDownload> _channel = Channel.CreateUnbounded<QueuedDownload>();
    private readonly ObservableCollection<DownloadTaskSnapshot> _tasks = new();
    private readonly Dictionary<string, DownloadRequest> _requests = new();
    private readonly Dictionary<string, CancellationTokenSource> _cancellations = new();
    private readonly Dictionary<string, Guid> _activeRuns = new();
    private readonly HashSet<string> _removedActiveRuns = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _concurrencyGate = new();
    private readonly object _tasksGate = new();
    // The observable collection may trail the workers while the UI thread is busy.
    private readonly Dictionary<string, DownloadTaskSnapshot> _snapshots = new();
    private readonly Action<Action> _dispatch;
    private TaskCompletionSource _capacityChanged = CreateCapacityChangedSignal();
    private int _runningDownloads;
    private int _processorStarted;

    public DownloadQueueService(IDownloadEngine engine)
        : this(engine, new AppConfig())
    {
    }

    public DownloadQueueService(IDownloadEngine engine, AppConfig appConfig, Action<Action>? dispatch = null)
    {
        _engine = engine;
        _appConfig = appConfig;
        _dispatch = dispatch ?? Dispatch;
        Tasks = new ReadOnlyObservableCollection<DownloadTaskSnapshot>(_tasks);
    }

    public ReadOnlyObservableCollection<DownloadTaskSnapshot> Tasks { get; }

    public int ActiveCount => CountByStatus(DownloadTaskStatus.Downloading);

    public int FailedCount => CountByStatus(DownloadTaskStatus.Failed);

    public int CompletedCount => CountByStatus(DownloadTaskStatus.Completed);

    public double TotalBytesPerSecond
    {
        get
        {
            lock (_tasksGate)
            {
                return _snapshots.Values
                    .Where(item => item.Status == DownloadTaskStatus.Downloading)
                    .Sum(item => item.BytesPerSecond);
            }
        }
    }

    public async Task EnqueueAsync(DownloadRequest request, CancellationToken cancellationToken = default)
    {
        CancellationTokenSource downloadCancellation;
        Guid runId;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_activeRuns.ContainsKey(request.Id))
            {
                throw new InvalidOperationException($"Download task '{request.Id}' already exists.");
            }

            Directory.CreateDirectory(request.OutputDirectory);
            _requests[request.Id] = request;
            downloadCancellation = new CancellationTokenSource();
            _cancellations[request.Id] = downloadCancellation;
            runId = Guid.NewGuid();
            _activeRuns[request.Id] = runId;
            Upsert(DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Queued));
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await _channel.Writer.WriteAsync(new QueuedDownload(request, downloadCancellation, runId), cancellationToken);
            EnsureProcessorStarted();
        }
        catch
        {
            await RollbackRegistrationAsync(request.Id, runId, downloadCancellation);
            throw;
        }
    }

    public async Task CancelAsync(string id, CancellationToken cancellationToken = default)
    {
        Task cancellation;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            cancellation = CancelCore(id);
        }
        finally
        {
            _gate.Release();
        }
        await cancellation;
    }

    private Task CancelCore(string id)
    {
        if (!_cancellations.TryGetValue(id, out var cancellation) || !_removedActiveRuns.Add(id))
            return Task.CompletedTask;

        _requests.Remove(id);
        Remove(id);
        // Mark the token immediately, but do not run engine callbacks under _gate.
        return cancellation.CancelAsync();
    }

    public async Task CancelAllAsync(CancellationToken cancellationToken = default)
    {
        Task[] cancellations;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            cancellations = _activeRuns.Keys.Select(CancelCore).ToArray();
        }
        finally
        {
            _gate.Release();
        }

        await Task.WhenAll(cancellations);
    }

    public void UpdateMaxConcurrentDownloads(int value)
    {
        if (value < 1)
            return;

        _appConfig.MaxConcurrentDownloads = Math.Clamp(value, 1, 10);
        SignalCapacityChanged();
    }

    public Task PauseAsync(string id, CancellationToken cancellationToken = default)
    {
        return CancelAsync(id, cancellationToken);
    }

    public void ClearCompleted()
    {
        lock (_tasksGate)
        {
            var completed = _snapshots.Values
                .Where(item => item.Status == DownloadTaskStatus.Completed)
                .Select(item => item.Id)
                .ToList();
            foreach (var id in completed)
                Remove(id);
        }
    }

    public async Task RetryFailedAsync(CancellationToken cancellationToken = default)
    {
        List<string> failedIds;
        lock (_tasksGate)
        {
            failedIds = _snapshots.Values
                .Where(item => item.Status == DownloadTaskStatus.Failed)
                .Select(item => item.Id)
                .ToList();
        }

        foreach (var id in failedIds)
            await RetryAsync(id, cancellationToken);
    }

    public async Task RetryAsync(string id, CancellationToken cancellationToken = default)
    {
        DownloadRequest request;
        CancellationTokenSource downloadCancellation;
        Guid runId;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_requests.TryGetValue(id, out var storedRequest))
                throw new InvalidOperationException($"Download task '{id}' does not exist.");

            request = storedRequest;

            if (_activeRuns.ContainsKey(id))
                throw new InvalidOperationException($"Download task '{id}' is still active.");

            if (GetStatus(id) is not DownloadTaskStatus.Failed and not DownloadTaskStatus.Cancelled)
                throw new InvalidOperationException($"Download task '{id}' cannot be retried.");

            downloadCancellation = new CancellationTokenSource();
            _cancellations[id] = downloadCancellation;
            runId = Guid.NewGuid();
            _activeRuns[id] = runId;
            Upsert(DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Queued));
        }
        finally
        {
            _gate.Release();
        }

        try
        {
            await _channel.Writer.WriteAsync(new QueuedDownload(request, downloadCancellation, runId), cancellationToken);
            EnsureProcessorStarted();
        }
        catch
        {
            await RollbackRegistrationAsync(id, runId, downloadCancellation);
            throw;
        }
    }

    private void EnsureProcessorStarted()
    {
        if (Interlocked.Exchange(ref _processorStarted, 1) == 0)
            _ = ObserveAsync(Task.Run(ProcessQueueAsync));
    }

    private async Task ProcessQueueAsync()
    {
        await foreach (var queuedDownload in _channel.Reader.ReadAllAsync())
        {
            await WaitForDownloadSlotAsync();
            _ = ObserveAsync(Task.Run(() => ProcessRequestAsync(queuedDownload)));
        }
    }

    private static async Task ObserveAsync(Task work)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Trace.TraceError("Download worker stopped unexpectedly ({0}).", ex.GetType().Name);
        }
    }

    private async Task ProcessRequestAsync(QueuedDownload queuedDownload)
    {
        var request = queuedDownload.Request;
        var cancellation = queuedDownload.Cancellation;
        var runId = queuedDownload.RunId;
        var finalSnapshot = DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Cancelled);
        try
        {
            if (cancellation.IsCancellationRequested)
                throw new OperationCanceledException(cancellation.Token);

            TryUpsertForRun(request.Id, runId, DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Downloading));
            await _engine.DownloadAsync(
                request,
                Path.Combine(request.OutputDirectory, request.FileName),
                new InlineProgress(snapshot => TryUpsertForRun(request.Id, runId, snapshot)),
                cancellation.Token);
            finalSnapshot = DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Completed);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            finalSnapshot = DownloadTaskSnapshot.FromRequest(request, DownloadTaskStatus.Cancelled);
        }
        catch (Exception ex)
        {
            finalSnapshot = DownloadTaskSnapshot.FromRequest(
                request,
                DownloadTaskStatus.Failed,
                $"{request.FileName}: {ex.Message}");
        }
        finally
        {
            try
            {
                await CompleteActiveRunAsync(request.Id, runId, cancellation, finalSnapshot);
            }
            catch (Exception ex)
            {
                Trace.TraceError("Download completion failed ({0}).", ex.GetType().Name);
                await RollbackRegistrationAsync(request.Id, runId, cancellation);
            }
            finally
            {
                ReleaseDownloadSlot();
            }
        }
    }

    private async Task RollbackRegistrationAsync(
        string id,
        Guid runId,
        CancellationTokenSource cancellation)
    {
        await _gate.WaitAsync();
        try
        {
            if (_activeRuns.TryGetValue(id, out var currentRun) && currentRun == runId)
            {
                _activeRuns.Remove(id);
                _requests.Remove(id);
                _removedActiveRuns.Remove(id);
                Remove(id);
            }

            if (_cancellations.TryGetValue(id, out var current)
                && ReferenceEquals(current, cancellation))
            {
                _cancellations.Remove(id);
                current.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WaitForDownloadSlotAsync()
    {
        while (true)
        {
            Task waitForCapacity;
            lock (_concurrencyGate)
            {
                if (_runningDownloads < GetMaxConcurrentDownloads())
                {
                    _runningDownloads++;
                    return;
                }

                waitForCapacity = _capacityChanged.Task;
            }

            await waitForCapacity;
        }
    }

    private void ReleaseDownloadSlot()
    {
        lock (_concurrencyGate)
        {
            if (_runningDownloads > 0)
                _runningDownloads--;
        }

        SignalCapacityChanged();
    }

    private int GetMaxConcurrentDownloads()
    {
        return Math.Clamp(_appConfig.MaxConcurrentDownloads, 1, 10);
    }

    private void SignalCapacityChanged()
    {
        lock (_concurrencyGate)
        {
            _capacityChanged.TrySetResult();
            _capacityChanged = CreateCapacityChangedSignal();
        }
    }

    private static TaskCompletionSource CreateCapacityChangedSignal()
    {
        return new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task CompleteActiveRunAsync(
        string id,
        Guid runId,
        CancellationTokenSource cancellation,
        DownloadTaskSnapshot finalSnapshot)
    {
        await _gate.WaitAsync();
        try
        {
            if (_activeRuns.TryGetValue(id, out var currentRun)
                && currentRun == runId)
            {
                if (!_removedActiveRuns.Remove(id))
                    Upsert(finalSnapshot);
                if (finalSnapshot.Status == DownloadTaskStatus.Completed)
                    _requests.Remove(id);
                _activeRuns.Remove(id);
            }

            if (_cancellations.TryGetValue(id, out var current)
                && ReferenceEquals(current, cancellation))
            {
                _cancellations.Remove(id);
                current.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void TryUpsertForRun(string id, Guid runId, DownloadTaskSnapshot snapshot)
    {
        _gate.Wait();
        try
        {
            if (!_activeRuns.TryGetValue(id, out var currentRun)
                || currentRun != runId
                || _removedActiveRuns.Contains(id))
                return;

            Upsert(snapshot);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Upsert(DownloadTaskSnapshot snapshot)
    {
        lock (_tasksGate)
            _snapshots[snapshot.Id] = snapshot;
        _dispatch(() => RefreshTask(snapshot.Id));
    }

    private void Remove(string id)
    {
        lock (_tasksGate)
            _snapshots.Remove(id);
        _dispatch(() => RefreshTask(id));
    }

    private static void Dispatch(Action action)
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(action);
        else
            action();
    }

    private void RefreshTask(string id)
    {
        lock (_tasksGate)
        {
            // Resolve by ID at delivery time. An old callback may arrive after
            // cancellation, completion, or even the next run of this same ID.
            var latest = _snapshots.GetValueOrDefault(id);
            var current = _tasks.FirstOrDefault(task => task.Id == id);
            if (ReferenceEquals(current, latest))
                return;

            if (current is null)
                _tasks.Add(latest!);
            else if (latest is null)
                _tasks.Remove(current);
            else
                _tasks[_tasks.IndexOf(current)] = latest;
        }
    }

    private DownloadTaskStatus? GetStatus(string id)
    {
        lock (_tasksGate)
        {
            return _snapshots.GetValueOrDefault(id)?.Status;
        }
    }

    private int CountByStatus(DownloadTaskStatus status)
    {
        lock (_tasksGate)
        {
            return _snapshots.Values.Count(item => item.Status == status);
        }
    }

    private sealed class InlineProgress : IProgress<DownloadTaskSnapshot>
    {
        private readonly Action<DownloadTaskSnapshot> _report;

        public InlineProgress(Action<DownloadTaskSnapshot> report)
        {
            _report = report;
        }

        public void Report(DownloadTaskSnapshot value)
        {
            _report(value);
        }
    }

    private sealed record QueuedDownload(DownloadRequest Request, CancellationTokenSource Cancellation, Guid RunId);
}
