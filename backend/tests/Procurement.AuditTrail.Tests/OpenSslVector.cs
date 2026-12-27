namespace Procurement.AuditTrail.Tests;

/// <summary>One signature made with the OpenSSL command line (its private key was thrown away). Public data only.</summary>
internal static class OpenSslVector
{
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEqfGCk0u3CgYMi5cNo9FQ+CEcaGLuB63ZEIh7a8eO3Wx1AaHOGDNCr6ma94t7BH0mVu9TxDI0JVqyiMCf+HZ98Q==";
    public const string Signature = "v/Q6xW0jAtSyA/T6A6NDxjmRDJJwann9yOFB1EsmsraUkYw+fu4oziQXF5LklagF7ggXfMU1H5eG5PQRDKdz8g==";
    public const string SignedText = """{"algorithm":"ES256","body":{"x":1},"context":"vsl-gov/checkpoint/v1","envelopeVersion":"1","keyId":"a4f39d2fd7fa30bc57a8776661c903f08c207f49b4e94e129ccf6dff03f80751","signatureFormat":"IEEE_P1363"}""";
}
