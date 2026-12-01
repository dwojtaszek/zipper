namespace Zipper;

/// <summary>
/// Monitors and reports performance metrics during file generation.
/// Consolidates progress tracking and performance metrics into a single class.
/// </summary>
public class PerformanceMonitor
{
    private readonly TimeProvider timeProvider;
    private long filesCompleted;
    private long totalFiles;
    private long startTimestamp;
    private TimeSpan elapsed;
    private bool isRunning;
    private DateTimeOffset lastProgressUpdate;
    private double lastDisplayedPercentage;
    private readonly Lock syncRoot = new();

    public PerformanceMonitor() : this(TimeProvider.System)
    {
    }

    internal PerformanceMonitor(TimeProvider timeProvider)
    {
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        this.lastProgressUpdate = this.timeProvider.GetUtcNow();
    }

    /// <summary>
    /// Starts performance monitoring for a new operation.
    /// </summary>
    /// <param name="totalFiles">Total number of files to process.</param>
    public void Start(long totalFiles)
    {
        lock (this.syncRoot)
        {
            this.totalFiles = totalFiles;
            Interlocked.Exchange(ref this.filesCompleted, 0);
            this.lastDisplayedPercentage = 0;
            this.lastProgressUpdate = this.timeProvider.GetUtcNow();
            this.startTimestamp = this.timeProvider.GetTimestamp();
            this.elapsed = TimeSpan.Zero;
            this.isRunning = true;
        }
    }

    /// <summary>
    /// Report completion of a batch of files.
    /// </summary>
    /// <param name="count">Number of files completed in this batch.</param>
    public void ReportFilesCompleted(long count)
    {
        var completed = Interlocked.Add(ref this.filesCompleted, count);

        var now = this.timeProvider.GetUtcNow();
        lock (this.syncRoot)
        {
            if ((now - this.lastProgressUpdate).TotalMilliseconds >= 100) // Update every 100ms
            {
                this.lastProgressUpdate = now;
                this.ReportProgress(completed, this.totalFiles);
            }
        }
    }

    /// <summary>
    /// Gets the total number of files passed to the most recent <see cref="Start"/> call.
    /// </summary>
    internal long TotalFiles
    {
        get
        {
            lock (this.syncRoot)
            {
                return this.totalFiles;
            }
        }
    }

    /// <summary>
    /// Get current completion count.
    /// </summary>
    /// <returns>Number of files completed so far.</returns>
    public long GetCompletedCount()
    {
        return Interlocked.Read(ref this.filesCompleted);
    }

    /// <summary>
    /// Force immediate progress report.
    /// </summary>
    /// <param name="completed">Number of files completed.</param>
    /// <param name="total">Total number of files.</param>
    public void ReportProgress(long completed, long total)
    {
        // Disable progress bar in CI environments to prevent hangs
        if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.Ordinal))
        {
            return;
        }

        var percentage = total > 0 ? (double)completed / total * 100 : 0;
        var elapsedTime = this.GetElapsedTime();
        var rate = elapsedTime.TotalSeconds > 0 ? completed / elapsedTime.TotalSeconds : 0;
        var eta = rate > 0 ? TimeSpan.FromSeconds((total - completed) / rate) : TimeSpan.Zero;

        lock (this.syncRoot)
        {
            // Only display progress when there's a meaningful change (at least 1% or completion)
            if (percentage > this.lastDisplayedPercentage + 1 || percentage >= 100)
            {
                this.lastDisplayedPercentage = percentage;
                Console.Write($"\rProgress: {completed:N0} / {total:N0} files ({percentage:F1}%) - {rate:F1} files/sec - ETA: {eta:hh\\:mm\\:ss}          ");
            }
        }
    }

    /// <summary>
    /// Write a final newline to clean up progress display.
    /// </summary>
    public void FinalizeProgress()
    {
        // Disable in CI environments
        if (string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.Ordinal))
        {
            return;
        }

        Console.WriteLine(); // New line after progress
    }

    /// <summary>
    /// Stops monitoring and returns performance metrics.
    /// </summary>
    /// <returns>Performance metrics for the completed operation.</returns>
    public PerformanceMetrics Stop()
    {
        TimeSpan capturedElapsed;
        long capturedCompleted;
        lock (this.syncRoot)
        {
            if (this.isRunning)
            {
                this.elapsed = this.timeProvider.GetElapsedTime(this.startTimestamp);
                this.isRunning = false;
            }

            capturedElapsed = this.elapsed;
            capturedCompleted = Interlocked.Read(ref this.filesCompleted);
        }

        var rate = capturedElapsed.TotalSeconds > 0 ? capturedCompleted / capturedElapsed.TotalSeconds : 0;

        return new PerformanceMetrics
        {
            ElapsedMilliseconds = capturedElapsed.TotalMilliseconds,
            FilesCompleted = capturedCompleted,
            FilesPerSecond = rate,
            AverageTimePerFile = capturedElapsed.TotalMilliseconds / Math.Max(capturedCompleted, 1),
        };
    }

    private TimeSpan GetElapsedTime()
    {
        lock (this.syncRoot)
        {
            return this.isRunning
                ? this.timeProvider.GetElapsedTime(this.startTimestamp)
                : this.elapsed;
        }
    }
}

/// <summary>
/// Performance metrics captured during file generation.
/// </summary>
public class PerformanceMetrics
{
    /// <summary>
    /// Gets or sets the total elapsed time in milliseconds.
    /// </summary>
    public double ElapsedMilliseconds { get; set; }

    /// <summary>
    /// Gets or sets the number of files completed.
    /// </summary>
    public long FilesCompleted { get; set; }

    /// <summary>
    /// Gets or sets the files processed per second.
    /// </summary>
    public double FilesPerSecond { get; set; }

    /// <summary>
    /// Gets or sets the average time per file in milliseconds.
    /// </summary>
    public double AverageTimePerFile { get; set; }
}
