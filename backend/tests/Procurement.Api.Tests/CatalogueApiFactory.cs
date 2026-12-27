using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Procurement.Api.Tests.Identity;

namespace Procurement.Api.Tests;

/// <summary>
/// Starts the REAL API in memory, pointed at a throw-away SQLite file in the temp folder.
/// On startup the API itself applies the migration and seeds the sample catalogue,
/// so these tests also exercise that startup path. backend/data/procurement.db is never touched.
/// </summary>
public sealed class CatalogueApiFactory : WebApplicationFactory<Program>
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"procurement-api-test-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Procurement"] = $"Data Source={_databasePath};Pooling=False",
            }));
    }

    /// <summary>Phase 10: the application needs a signed-in Requester. The client signs in through the real endpoint.</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        TestSignIn.AsRequester(this, client);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            try
            {
                File.Delete(_databasePath);
                foreach (var other in new[] { ".identity.db", ".governance-audit.db" })
                {
                    File.Delete(Path.Combine(Path.GetDirectoryName(_databasePath)!, Path.GetFileNameWithoutExtension(_databasePath) + other));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover temp file is harmless.
            }
        }
    }
}
