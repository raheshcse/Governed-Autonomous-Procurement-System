using System.Runtime.CompilerServices;

namespace Procurement.AuditTrail.Tests;

internal static class TestIdentitySettings
{
    /// <summary>
    /// For every application that the tests start: the Data Protection keys go to a throw-away folder, not into the profile of whoever runs the tests, and the limit of assistant
    /// requests is out of the way (the tests of the limit set their own value).
    /// </summary>
    [ModuleInitializer]
    internal static void Set()
    {
        Environment.SetEnvironmentVariable("Identity__KeyFolder", Directory.CreateTempSubdirectory("identity-keys-").FullName);
        Environment.SetEnvironmentVariable("ProcurementAgent__RequestsPerMinutePerUser", "100000");
    }
}
