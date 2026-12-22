namespace MongoDB.AgentFramework.Tests.Infrastructure;

public static class MongoTestEnvironment
{
    // Pinned to an immutable, date-stamped tag. This build is MongoDB 8.3.2 (mongot 1.69.0), the image `latest`
    // resolved to locally on 2026-12-02 (digest sha256:d969ee06...); the undated `8.3.2` tag is rebuilt in place.
    // Check with `docker run --rm --entrypoint mongod mongodb/mongodb-atlas-local:<tag> --version`.
    // Hybrid search ($rankFusion) needs MongoDB 8 or later.
    public const string AtlasLocalImage = "mongodb/mongodb-atlas-local:8.3.2-20260608T114107Z";

    internal const string UnavailableMessage =
        "MongoDB is not available. Integration tests need Docker running (for the Atlas-local container) " +
        "or MONGODB_URI set to an existing deployment.";

    private static string? s_uri;

    public static string Uri
    {
        get => s_uri ?? throw new InvalidOperationException(UnavailableMessage);
        internal set => s_uri = value;
    }

    // MongoDB database names are limited to 63 bytes; truncate the test name, never the unique suffix.
    public static string CreateDatabaseName(string testName) =>
        $"aftest_{(testName.Length > 40 ? testName[..40] : testName)}_{Guid.NewGuid().ToString("N")[..8]}";
}
