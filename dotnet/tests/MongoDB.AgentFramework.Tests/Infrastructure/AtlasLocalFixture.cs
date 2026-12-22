using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Docker.DotNet.Models;

[assembly: AssemblyFixture(typeof(MongoDB.AgentFramework.Tests.Infrastructure.AtlasLocalFixture))]

namespace MongoDB.AgentFramework.Tests.Infrastructure;

/// <summary>
/// One Atlas-local container per test process, unless MONGODB_URI points at an existing deployment.
/// Atlas-local is a single-node replica set with Atlas Search and Vector Search, so transactions,
/// $vectorSearch, $search and $rankFusion all work.
/// </summary>
/// <remarks>
/// <para>
/// The container starts on first use, not when the assembly fixture is created: xUnit creates assembly fixtures
/// before any test runs, even when a filter such as <c>Category!=Integration</c> selects no integration test, and
/// unit-only runs must not need Docker or pay for a container start. Integration tests call
/// <see cref="EnsureStartedAsync"/> (in their <c>InitializeAsync</c>) before reading <see cref="MongoTestEnvironment.Uri"/>.
/// A failed start is cached, so every integration test fails fast with the same exception.
/// </para>
/// <para>
/// This file and <see cref="MongoTestEnvironment"/> are also compiled into IngestionSamples.Tests (linked in its
/// project file), so each test assembly has its own fixture and its own container.
/// </para>
/// </remarks>
public sealed class AtlasLocalFixture : IAsyncLifetime
{
    private const string LoopbackAddress = "127.0.0.1";

    private static readonly Lazy<Task> s_start = new(StartAsync);
    private static IContainer? s_container;

    public static Task EnsureStartedAsync() => s_start.Value;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (s_container is not null)
        {
            await s_container.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task StartAsync()
    {
        string? external = Environment.GetEnvironmentVariable("MONGODB_URI");
        if (!string.IsNullOrWhiteSpace(external))
        {
            MongoTestEnvironment.Uri = external;
            return;
        }

        try
        {
            // Testcontainers 4.17 obsoletes the parameterless ContainerBuilder() + WithImage(...) form.
            // The container has no authentication, so publish its port on the loopback interface only.
            s_container = new ContainerBuilder(MongoTestEnvironment.AtlasLocalImage)
                .WithPortBinding(27017, assignRandomHostPort: true)
                .WithCreateParameterModifier(parameters =>
                {
                    parameters.HostConfig ??= new HostConfig();
                    parameters.HostConfig.PortBindings ??= new Dictionary<string, IList<PortBinding>>();
                    parameters.HostConfig.PortBindings["27017/tcp"] =
                        [new PortBinding { HostIP = LoopbackAddress, HostPort = "0" }];
                })
                .WithWaitStrategy(Wait.ForUnixContainer().UntilContainerIsHealthy())
                .Build();
            await s_container.StartAsync().ConfigureAwait(false);
        }
        catch (DockerUnavailableException exception)
        {
            throw new InvalidOperationException(MongoTestEnvironment.UnavailableMessage, exception);
        }

        MongoTestEnvironment.Uri =
            $"mongodb://{LoopbackAddress}:{s_container.GetMappedPublicPort(27017)}/?directConnection=true";
    }
}
