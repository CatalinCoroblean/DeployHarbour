using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using Win32Packager.Core.Common;

namespace Win32Packager.App.Services;

public enum JobState { Queued, Running, Succeeded, Failed, Stopped }

/// <summary>One unit of background work: a build, a test, a publish to one tenant, a search.</summary>
public sealed partial class Job : ObservableObject
{
    internal Job(string name, Func<JobContext, Task> work)
    {
        Name = name;
        Work = work;
    }

    public string Name { get; }
    internal Func<JobContext, Task> Work { get; }
    internal CancellationTokenSource Cancellation { get; } = new();

    [ObservableProperty] private JobState _state = JobState.Queued;
    [ObservableProperty] private string _status = "Queued";
    [ObservableProperty] private double? _progress;
    [ObservableProperty] private string? _error;

    public bool IsActive => State is JobState.Queued or JobState.Running;

    partial void OnStateChanged(JobState value) => OnPropertyChanged(nameof(IsActive));

    public Task Completion => _completion.Task;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal void Complete() => _completion.TrySetResult();
}

/// <summary>What a job writes to: the Activity log, its own status line, and its cancellation.</summary>
public sealed class JobContext(Job job, ActivityLog log) : IProgressLog
{
    public Job Job { get; } = job;
    public CancellationToken Token => Job.Cancellation.Token;

    public void Write(LogLevel level, string message)
    {
        log.Add(level, message, Job.Name);
        if (level != LogLevel.Info) return;
        Ui.Post(() => Job.Status = message);
    }

    public void Progress(string status, double? fraction = null)
        => Ui.Post(() => { Job.Status = status; Job.Progress = fraction; });
}

/// <summary>
/// Runs jobs one at a time, in order, so builds never fight over the disk or the network and a VM test never
/// overlaps an install. Jobs can be stopped; queued jobs can be removed.
/// </summary>
public sealed partial class JobQueue : ObservableObject
{
    private readonly ActivityLog _log;
    private bool _running;

    public JobQueue(ActivityLog log) => _log = log;

    public ObservableCollection<Job> Pending { get; } = [];
    public ObservableCollection<Job> History { get; } = [];

    [ObservableProperty] private Job? _current;

    public bool IsBusy => Current is not null;
    public int PendingCount => Pending.Count;

    partial void OnCurrentChanged(Job? value) => OnPropertyChanged(nameof(IsBusy));

    public Job Enqueue(string name, Func<JobContext, Task> work)
    {
        var job = new Job(name, work);
        Pending.Add(job);
        OnPropertyChanged(nameof(PendingCount));
        _ = PumpAsync();
        return job;
    }

    public void Stop(Job job)
    {
        if (Pending.Remove(job))
        {
            job.State = JobState.Stopped;
            job.Status = "Removed from the queue";
            job.Complete();
            OnPropertyChanged(nameof(PendingCount));
            return;
        }
        job.Status = "Stopping...";
        job.Cancellation.Cancel();
    }

    public void ClearPending()
    {
        foreach (var job in Pending.ToList()) Stop(job);
    }

    private async Task PumpAsync()
    {
        if (_running) return;
        _running = true;
        try
        {
            while (Pending.Count > 0)
            {
                var job = Pending[0];
                Pending.RemoveAt(0);
                OnPropertyChanged(nameof(PendingCount));
                Current = job;
                job.State = JobState.Running;
                job.Status = "Starting";
                _log.Add(LogLevel.Info, "Started", job.Name);
                var context = new JobContext(job, _log);
                try
                {
                    // Work runs on the thread pool; the UI stays responsive whatever the job does.
                    await Task.Run(() => job.Work(context), job.Cancellation.Token);
                    job.State = JobState.Succeeded;
                    job.Progress = null;
                    if (job.Status is "Starting") job.Status = "Done";
                    _log.Add(LogLevel.Info, "Finished", job.Name);
                }
                catch (OperationCanceledException)
                {
                    job.State = JobState.Stopped;
                    job.Status = "Stopped";
                    _log.Add(LogLevel.Warn, "Stopped by the user", job.Name);
                }
                catch (Exception ex)
                {
                    job.State = JobState.Failed;
                    job.Error = FriendlyError.Explain(ex);
                    job.Status = job.Error;
                    _log.Add(LogLevel.Error, job.Error, job.Name);
                    CrashLog.Write(ex);
                }
                finally
                {
                    job.Complete();
                    History.Insert(0, job);
                    while (History.Count > 200) History.RemoveAt(History.Count - 1);
                    Current = null;
                }
            }
        }
        finally
        {
            _running = false;
        }
    }
}

public sealed record ActivityEntry(DateTime Time, LogLevel Level, string Source, string Message)
{
    public string TimeText => Time.ToString("HH:mm:ss");
    public string LevelText => Level switch { LogLevel.Warn => "Warning", LogLevel.Error => "Error", _ => "Info" };
}

/// <summary>Everything that happened this session, shown on the Activity page and written to a daily log file (kept 60 days).</summary>
public sealed class ActivityLog
{
    private readonly object _gate = new();
    private readonly string _file;

    public ActivityLog()
    {
        Directory.CreateDirectory(AppPaths.Logs);
        _file = Path.Combine(AppPaths.Logs, $"Activity-{DateTime.Now:yyyy-MM-dd}.log");
        try
        {
            foreach (var old in Directory.EnumerateFiles(AppPaths.Logs, "Activity-*.log").Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-60)))
                File.Delete(old);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public ObservableCollection<ActivityEntry> Entries { get; } = [];
    public string FilePath => _file;

    public event Action<ActivityEntry>? Added;

    public void Add(LogLevel level, string message, string source = "Win32Packager")
    {
        var entry = new ActivityEntry(DateTime.Now, level, source, message);
        lock (_gate)
        {
            try { File.AppendAllText(_file, $"{entry.Time:yyyy-MM-dd HH:mm:ss} {entry.LevelText,-7} [{source}] {message}{Environment.NewLine}"); }
            catch (IOException) { }
        }
        Ui.Post(() =>
        {
            Entries.Add(entry);
            while (Entries.Count > 5000) Entries.RemoveAt(0);
            Added?.Invoke(entry);
        });
    }
}

public static class Ui
{
    public static void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    public static Task RunAsync(Func<Task> action)
    {
        var dispatcher = Application.Current.Dispatcher;
        return dispatcher.CheckAccess() ? action() : dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    public static Task<T> RunAsync<T>(Func<Task<T>> action)
    {
        var dispatcher = Application.Current.Dispatcher;
        return dispatcher.CheckAccess() ? action() : dispatcher.InvokeAsync(action).Task.Unwrap();
    }
}
