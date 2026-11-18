using EchoWave.Application.Abstractions;
using EchoWave.Application.Propagation;
using EchoWave.Infrastructure.Imaging;
using EchoWave.Infrastructure.Inference;
using EchoWave.Infrastructure.Persistence;
using EchoWave.Infrastructure.Propagation;
using EchoWave.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EchoWave.Infrastructure;

public static class DependencyInjection
{
    /// <summary>The database, file storage, image codec, password hashing, inference client and propagation worker.</summary>
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("EchoWave");
        if (string.IsNullOrWhiteSpace(connection) || connection.Contains("set-with-dotnet-user-secrets", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "ConnectionStrings:EchoWave is not set. Set it with: dotnet user-secrets set \"ConnectionStrings:EchoWave\" \"Host=...;Password=...\"");
        }

        services.AddDbContext<AppDbContext>(builder => builder.UseNpgsql(connection).UseSnakeCaseNamingConvention());
        services.AddScoped<IAppDbContext>(provider => provider.GetRequiredService<AppDbContext>());

        services.Configure<StorageOptions>(configuration.GetSection("Storage"));
        services.AddSingleton<IArtifactStore, FileArtifactStore>();
        services.AddSingleton<IImageCodec, StbImageCodec>();
        services.AddSingleton<IPasswordService, PasswordService>();
        services.AddSingleton(TimeProvider.System);

        services.Configure<InferenceServiceOptions>(configuration.GetSection("InferenceService"));
        // The request timeout is applied per call, so the client's own limit stays out of the way.
        services.AddHttpClient<RemotePythonPropagationService>(client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddTransient<IPropagationService>(provider => provider.GetRequiredService<RemotePythonPropagationService>());
        services.AddTransient<ILoopDecoder>(provider => provider.GetRequiredService<RemotePythonPropagationService>());
        services.AddTransient<IChangeScoreService>(provider => provider.GetRequiredService<RemotePythonPropagationService>());

        services.Configure<WorkerOptions>(configuration.GetSection("PropagationWorker"));
        services.AddSingleton<PropagationSignal>();
        services.AddSingleton<IPropagationSignal>(provider => provider.GetRequiredService<PropagationSignal>());
        services.AddScoped<PropagationJobRunner>();
        services.AddHostedService<PropagationJobWorker>();
        return services;
    }
}
