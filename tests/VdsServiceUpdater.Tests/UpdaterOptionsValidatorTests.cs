using Xunit;
using VdsServiceUpdater.Options;

namespace VdsServiceUpdater.Tests;

public class UpdaterOptionsValidatorTests
{
    private static UpdaterOptions Valid()
    {
        var o = new UpdaterOptions();
        o.Deploy.AllowedImagePrefixes = ["ghcr.io/org/"];
        o.Targets.Add(new TargetOptions { Name = "main", Type = TargetType.Compose, File = "/opt/stacks/main/compose.yml" });
        return o;
    }

    private static string? Failure(UpdaterOptions o) =>
        new UpdaterOptionsValidator().Validate(null, o).FailureMessage;

    [Fact]
    public void Valid_configuration_passes() => Assert.Null(Failure(Valid()));

    [Fact]
    public void Valid_token_and_networks_pass()
    {
        var o = Valid();
        o.Auth.Token = new string('x', 16);
        o.Proxy.KnownProxies.Add("172.18.0.1");
        o.Proxy.KnownNetworks.Add("172.16.0.0/12");
        Assert.Null(Failure(o));
    }

    [Fact]
    public void One_shot_patterns_are_valid_for_compose_and_ignore_case()
    {
        var o = Valid();
        o.Targets[0].OneShot.Add("migrat*");
        Assert.Null(Failure(o));
        Assert.True(o.Targets[0].IsOneShot("Migrator"));
        Assert.False(o.Targets[0].IsOneShot("app"));
    }

    [Fact]
    public void Invalid_configurations_are_rejected_with_a_helpful_message()
    {
        var cases = new Dictionary<string, (Action<UpdaterOptions> Break, string Expected)>
        {
            ["no prefixes"] = (o => o.Deploy.AllowedImagePrefixes.Clear(), "AllowedImagePrefixes"),
            ["blank prefix"] = (o => o.Deploy.AllowedImagePrefixes.Add(" "), "AllowedImagePrefixes"),
            ["no targets"] = (o => o.Targets.Clear(), "Targets"),
            ["timeout too small"] = (o => o.Deploy.WaitTimeoutSeconds = 5, "WaitTimeoutSeconds"),
            ["short token"] = (o => o.Auth.Token = "short", "Token"),
            ["token with edge spaces"] = (o => o.Auth.Token = " " + new string('x', 20), "Token"),
            ["rate limit zero"] = (o => o.Security.RequestsPerMinute = 0, "RequestsPerMinute"),
            ["body limit tiny"] = (o => o.Security.MaxBodyBytes = 10, "MaxBodyBytes"),
            ["bad proxy ip"] = (o => o.Proxy.KnownProxies.Add("not-an-ip"), "KnownProxies"),
            ["bad network"] = (o => o.Proxy.KnownNetworks.Add("10.0.0.0/99"), "KnownNetworks"),
            ["relative backup dir"] = (o => o.Deploy.BackupDirectory = "backups", "BackupDirectory"),
            ["duplicate name"] = (o => o.Targets.Add(new TargetOptions { Name = "MAIN", File = "/opt/other.yml" }), "duplicated"),
            ["duplicate file"] = (o => o.Targets.Add(new TargetOptions { Name = "other", File = "/opt/stacks/main/compose.yml" }), "multiple targets"),
            ["relative file"] = (o => o.Targets[0].File = "compose.yml", "absolute path"),
            ["stack without name"] = (o => o.Targets[0].Type = TargetType.Stack, "StackName"),
            ["path traversal in name"] = (o => o.Targets[0].Name = "../x", "Name may contain"),
            ["blank protected mask"] = (o => o.Targets[0].Protected.Add(""), "Protected"),
            ["blank one-shot mask"] = (o => o.Targets[0].OneShot.Add(" "), "OneShot contains an empty pattern"),
            ["one-shot in stack"] = (o => { o.Targets[0].Type = TargetType.Stack; o.Targets[0].StackName = "s"; o.Targets[0].OneShot.Add("job"); }, "OneShot is supported only"),
        };

        foreach (var (name, (breakIt, expected)) in cases)
        {
            var o = Valid();
            breakIt(o);
            var failure = Failure(o);
            Assert.True(failure is not null && failure.Contains(expected), $"{name}: expected an error containing '{expected}', got: {failure ?? "success"}");
        }
    }
}
