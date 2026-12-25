using Xunit;
using VdsServiceUpdater.Docker;

namespace VdsServiceUpdater.Tests;

public class DockerJsonTests
{
    [Fact]
    public void Parses_container_with_and_without_health()
    {
        var a = DockerJson.ParseContainers(DockerTestData.Inspect("running", "healthy", 2, 0, "app:2")).Single();
        Assert.Equal(("running", "healthy", 2, "app:2"), (a.Status, a.Health, a.RestartCount, a.Image));

        var b = DockerJson.ParseContainers(DockerTestData.Inspect("exited", null, 0, 137, "app:2")).Single();
        Assert.Null(b.Health);
        Assert.Equal(137, b.ExitCode);
    }

    [Fact]
    public void Parses_start_time_and_compose_run_label()
    {
        var c = DockerJson.ParseContainers(
            """[{"Id":"a","State":{"Status":"exited","ExitCode":0,"StartedAt":"2026-12-25T10:00:00.5Z"},"Config":{"Image":"app:2","Labels":{"com.docker.compose.oneoff":"True"}}}]""").Single();
        Assert.Equal("2026-12-25T10:00:00.5Z", c.StartedAt);
        Assert.True(c.OneOff);
        Assert.False(DockerJson.ParseContainers(DockerTestData.Inspect("exited", null, 0, 0, "app:2")).Single().OneOff);
    }

    [Fact]
    public void Empty_output_means_no_containers() =>
        Assert.Empty(DockerJson.ParseContainers("  "));

    [Fact]
    public void Parses_service_with_update_status()
    {
        var s = DockerJson.ParseService(DockerTestData.Svc("app:2@sha256:abc", "completed", "T1", "done"));
        Assert.Equal(("app:2@sha256:abc", "completed", "T1", "done"), (s.Image, s.UpdateState, s.UpdateStartedAt, s.UpdateMessage));
    }

    [Fact]
    public void Parses_service_without_update_status()
    {
        var s = DockerJson.ParseService(DockerTestData.Svc("app:1", null, null));
        Assert.Equal("app:1", s.Image);
        Assert.Null(s.UpdateState);
    }
}

public class OutputSanitizerTests
{
    [Fact]
    public void Masks_known_secret_and_patterns()
    {
        var text = OutputSanitizer.Mask("login failed, secret-value-123 used; TOKEN=abc123 password: hunter2", ["secret-value-123"]);
        Assert.DoesNotContain("secret-value-123", text);
        Assert.DoesNotContain("abc123", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Contains("TOKEN=***", text);
    }

    [Theory]
    [InlineData("Host=db;Password=abc123;Database=x")]
    [InlineData("{\"password\":\"abc123\"}")]
    [InlineData("{\"password\" : \"a\\\"abc123\"}")]
    [InlineData("{\\\"password\\\":\\\"abc123\\\"}")]
    [InlineData("POSTGRES_PASSWORD=abc123")]
    [InlineData("PGPASSWORD=abc123")]
    [InlineData("Host=db;Pwd=abc123")]
    [InlineData("postgres://user:abc123@db/app")]
    [InlineData("postgres://user:p@abc123@db/app")]
    [InlineData("Authorization: Bearer abc123")]
    [InlineData("Password='a abc123'")]
    [InlineData("Password=\"a abc123\"")]
    [InlineData("Password=\"a\"\"b abc123\"")]
    public void Masks_secret_formats(string text)
    {
        var masked = OutputSanitizer.Mask(text, []);
        Assert.DoesNotContain("abc123", masked);
        Assert.Contains("***", masked);
    }

    [Theory]
    [InlineData("password authentication failed for user \"app\"")]
    [InlineData("unauthorized: authentication required")]
    [InlineData("Applying migration '20261225_AddOrders'. https://host:5000/v2/app@sha256")]
    public void Keeps_ordinary_text(string text) => Assert.Equal(text, OutputSanitizer.Mask(text, []));

    [Fact]
    public void Masking_json_keeps_neighbouring_fields() =>
        Assert.Equal("{\"password\":***,\"user\":\"bob\"}", OutputSanitizer.Mask("{\"password\":\"x\",\"user\":\"bob\"}", []));

    [Fact]
    public void Tail_keeps_the_end()
    {
        var t = OutputSanitizer.Tail(new string('a', 100) + "END", 10);
        Assert.EndsWith("END", t);
        Assert.True(t.Length <= 11);
    }
}
