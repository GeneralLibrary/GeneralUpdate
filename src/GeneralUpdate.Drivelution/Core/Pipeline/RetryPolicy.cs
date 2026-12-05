using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Execution;

namespace GeneralUpdate.Drivelution.Core.Pipeline;

/// <summary>
/// Configurable retry policy for pipeline step execution.
/// Retries are only performed for failures considered transient (see <see cref="IsTransient"/>),
/// unless a custom <c>shouldRetry</c> predicate is supplied.
/// </summary>
public class RetryPolicy
{
    private readonly Func<Exception, bool>? _shouldRetry;

    /// <summary>
    /// Maximum number of retry attempts.
    /// </summary>
    public int MaxRetries { get; }

    /// <summary>
    /// Delay between retries.
    /// </summary>
    public TimeSpan Delay { get; }

    /// <summary>
    /// Whether to use exponential backoff (doubles delay each retry).
    /// </summary>
    public bool UseExponentialBackoff { get; }

    /// <summary>
    /// Whether to add random jitter (0–25% of the computed delay) to backoff delays.
    /// </summary>
    public bool UseJitter { get; }

    /// <summary>
    /// Creates a retry policy from defaults (3 retries, 5s interval, no backoff).
    /// </summary>
    public static RetryPolicy Default { get; } = new(3, TimeSpan.FromSeconds(5));

    /// <summary>
    /// Creates a retry policy with no retries.
    /// </summary>
    public static RetryPolicy NoRetry { get; } = new(0, TimeSpan.Zero);

    /// <summary>
    /// Initializes a new retry policy.
    /// </summary>
    /// <param name="maxRetries">Maximum retry attempts.</param>
    /// <param name="delay">Delay between retries.</param>
    /// <param name="useExponentialBackoff">Whether to double delay each retry.</param>
    /// <param name="useJitter">Whether to add random jitter to backoff delays.</param>
    /// <param name="shouldRetry">Optional predicate deciding which exceptions are retryable.
    /// When null, <see cref="IsTransient"/> is used.</param>
    public RetryPolicy(
        int maxRetries,
        TimeSpan delay,
        bool useExponentialBackoff = false,
        bool useJitter = false,
        Func<Exception, bool>? shouldRetry = null)
    {
        MaxRetries = maxRetries;
        Delay = delay;
        UseExponentialBackoff = useExponentialBackoff;
        UseJitter = useJitter;
        _shouldRetry = shouldRetry;
    }

    /// <summary>
    /// Creates a RetryPolicy from <see cref="DrivelutionOptions"/>.
    /// </summary>
    public static RetryPolicy FromOptions(DrivelutionOptions? options)
    {
        if (options is null)
            return Default;

        return new RetryPolicy(
            options.DefaultRetryCount > 0 ? options.DefaultRetryCount : 3,
            TimeSpan.FromSeconds(options.DefaultRetryIntervalSeconds > 0 ? options.DefaultRetryIntervalSeconds : 5),
            useExponentialBackoff: options.UseExponentialBackoff,
            useJitter: options.UseRetryJitter);
    }

    /// <summary>
    /// Creates a RetryPolicy for a specific call. Per-strategy values win when set (&gt; 0);
    /// otherwise the options defaults are used.
    /// </summary>
    public static RetryPolicy FromStrategy(UpdateStrategy? strategy, DrivelutionOptions? options)
    {
        if (strategy is null)
            return FromOptions(options);

        var optionsPolicy = FromOptions(options);
        var retries = strategy.RetryCount > 0 ? strategy.RetryCount : optionsPolicy.MaxRetries;
        var delay = strategy.RetryIntervalSeconds > 0
            ? TimeSpan.FromSeconds(strategy.RetryIntervalSeconds)
            : optionsPolicy.Delay;

        return new RetryPolicy(
            retries,
            delay,
            useExponentialBackoff: optionsPolicy.UseExponentialBackoff,
            useJitter: optionsPolicy.UseJitter);
    }

    /// <summary>
    /// Default transient-failure predicate. Retryable:
    /// <list type="bullet">
    /// <item><see cref="CommandExecutionException"/> (external command failures; its CanRetry is honored)</item>
    /// <item><see cref="DriverInstallationException"/> / <see cref="DriverBackupException"/> (their CanRetry is honored)</item>
    /// <item><see cref="IOException"/> (transient file/device contention)</item>
    /// </list>
    /// Deterministic failures (validation, permissions, bad arguments) are never retried.
    /// </summary>
    public static bool IsTransient(Exception ex)
    {
        return ex switch
        {
            CommandExecutionException cex => cex.CanRetry,
            DriverInstallationException die => die.CanRetry,
            DriverBackupException dbe => dbe.CanRetry,
            IOException => true,
            _ => false
        };
    }

    /// <summary>
    /// Executes an asynchronous operation with retry logic.
    /// Only transient failures (per the configured predicate) are retried; all others and
    /// cancellations propagate immediately. When retries are exhausted, the last exception
    /// propagates to the caller unchanged.
    /// </summary>
    /// <param name="operation">The operation to execute.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The operation result.</returns>
    public async Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        int attempt = 0;

        while (true)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;  // Never retry cancellations
            }
            catch (Exception ex) when (attempt < MaxRetries && ShouldRetry(ex))
            {
                attempt++;
                GeneralTracer.Warn($"RetryPolicy: attempt {attempt}/{MaxRetries} failed with a transient error, retrying. {ex.Message}");
                await DelayAsync(attempt, cancellationToken);
            }
        }
        // Non-retryable exceptions and exhausted retries fall through to the caller unchanged
    }

    /// <summary>
    /// Executes an async operation returning a boolean, with retry logic.
    /// Returns false only after exhausting all retries.
    /// </summary>
    public async Task<bool> ExecuteWithRetryAsync(
        Func<CancellationToken, Task<bool>> operation,
        CancellationToken cancellationToken = default)
    {
        int attempt = 0;

        while (true)
        {
            try
            {
                if (await operation(cancellationToken))
                    return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ShouldRetry(ex))
            {
                // Transient failure — will retry if we have attempts left
                GeneralTracer.Warn($"RetryPolicy: attempt {attempt + 1}/{MaxRetries + 1} failed. {ex.Message}");
            }

            if (attempt >= MaxRetries)
                return false;

            attempt++;
            await DelayAsync(attempt, cancellationToken);
        }
    }

    private bool ShouldRetry(Exception ex)
    {
        if (_shouldRetry is not null)
            return _shouldRetry(ex);

        return IsTransient(ex);
    }

    /// <summary>
    /// Calculates the delay for a given retry attempt, applying exponential backoff and jitter if configured.
    /// </summary>
    private async Task DelayAsync(int attempt, CancellationToken cancellationToken)
    {
        var delay = UseExponentialBackoff
            ? TimeSpan.FromMilliseconds(Delay.TotalMilliseconds * Math.Pow(2, attempt - 1))
            : Delay;

        if (UseJitter && UseExponentialBackoff && delay > TimeSpan.Zero)
        {
            var jitterFactor = Random.Shared.NextDouble() * 0.25; // 0% – 25%
            delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * (1 + jitterFactor));
        }

        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, cancellationToken);
    }
}
