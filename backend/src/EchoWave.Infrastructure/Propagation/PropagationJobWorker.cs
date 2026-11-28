using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EchoWave.Infrastructure.Propagation;

public sealed class WorkerOptions
{
    /// <summary>Off in tests that run jobs themselves.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often to look for queued jobs when nothing wakes the worker.</summary>
    public int PollSeconds { get; set; } = 5;
}

/// <summary>Wakes the worker as soon as a job is queued.</summary>
public sealed class PropagationSignal : IPropagationSignal
{
    private readonly SemaphoreSlim signal = new(0, 1);

    public void JobQueued()
    {
        try
        {
            signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // already signalled
        }
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => signal.WaitAsync(timeout, ct);
}

/// <summary>
/// The background worker of LLD 5.2 (M5): at start-up it marks jobs left running as failed, then runs queued jobs one
/// at a time, interval by interval. One worker per API process, so the inference service gets one request at a time.
/// </summary>
public sealed class PropagationJobWorker(
    IServiceScopeFactory scopes,
    PropagationSignal signal,
    IOptions<WorkerOptions> options,
    ILogger<PropagationJobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("The propagation worker is disabled");
            return;
        }

        var recovered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var ranJob = false;
            try
            {
                using var scope = scopes.CreateScope();
                var runner = scope.ServiceProvider.GetRequiredService<PropagationJobRunner>();
                if (!recovered)
                {
                    await runner.RecoverAsync(stoppingToken);
                    recovered = true;
                }

                ranJob = await runner.RunNextJobAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                logger.LogError(error, "The propagation worker failed; it tries again on its next poll");
            }

            if (!ranJob)
            {
                try
                {
                    await signal.WaitAsync(TimeSpan.FromSeconds(options.Value.PollSeconds), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
