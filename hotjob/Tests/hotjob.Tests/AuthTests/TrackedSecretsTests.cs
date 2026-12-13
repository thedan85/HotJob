using System.Text.Json;
using System.Text.RegularExpressions;

namespace hotjob.Tests;

public sealed class TrackedSecretsTests
{
    private static JsonElement Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "hotjob.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "hotjob/appsettings.json")));
        return doc.RootElement.Clone();
    }

    [Fact]
    public void TrackedConfig_HasNoSecrets()
    {
        var root = Root();
        var conn = root.GetProperty("ConnectionStrings").GetProperty("DefaultConnection").GetString() ?? "";
        var pwd = Regex.Match(conn, "Password=([^;]*)").Groups[1].Value;
        Assert.Equal("", pwd);

        Assert.Equal("", root.GetProperty("Jwt").GetProperty("SecretKey").GetString() ?? "");

        var seed = root.GetProperty("Seed");
        if (seed.TryGetProperty("Admins", out var admins))
            Assert.Equal(0, admins.GetArrayLength());
        if (seed.TryGetProperty("Demo", out var demo))
        {
            Assert.Equal("", demo.GetProperty("EmployerPassword").GetString() ?? "");
            Assert.Equal("", demo.GetProperty("CandidatePassword").GetString() ?? "");
        }
    }
}
