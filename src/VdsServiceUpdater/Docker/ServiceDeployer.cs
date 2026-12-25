using System.Diagnostics;
using Microsoft.Extensions.Options;
using VdsServiceUpdater.Options;

namespace VdsServiceUpdater.Docker;

public sealed record ServiceApplyResult(string Service, ApplyFailure Failure, string Message)
{
    public bool Success => Failure == ApplyFailure.None;
}

/// <summary>
/// Применяет уже изменённый YAML: compose (pull + up --no-deps) или swarm (service update / stack deploy)
/// и ждёт готовности. Откат (восстановить файл и вызвать ApplyAsync со старыми образами) делает оркестратор.
/// </summary>
public sealed class ServiceDeployer(DockerCli docker, IOptions<UpdaterOptions> options, ILogger<ServiceDeployer> logger)
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    public async Task<(bool Ok, string Message)> ValidateFileAsync(TargetOptions target, CancellationToken ct)
    {
        var r = await docker.ComposeConfigCheckAsync(target, ct);
        return r.Success ? (true, "ok") : (false, Describe("File failed `docker compose config` validation", r));
    }

    public async Task<(bool Success, string? Error)> RemoveImageAsync(string image, CancellationToken ct)
    {
        var result = await docker.ImageRemoveAsync(image, ct);
        return result.Success
            ? (true, null)
            : (false, Describe("docker image rm failed", result));
    }

    /// <param name="images">сервис → полное значение image (как записано в файле), которое должно работать.</param>
    public async Task<IReadOnlyList<ServiceApplyResult>> ApplyAsync(
        TargetOptions target, IReadOnlyDictionary<string, string> images, TimeSpan timeout, CancellationToken ct)
    {
        if (images.Count == 0) return [];

        var clock = Stopwatch.StartNew();
        TimeSpan Remaining() => timeout - clock.Elapsed;

        logger.LogInformation("Applying {Type} deployment to {Target}: {Services}", target.Type, target.Name, images);
        var results = target.Type == TargetType.Compose
            ? await ApplyComposeAsync(target, images, Remaining, ct)
            : target.ApplyMode == StackApplyMode.StackDeploy
                ? await ApplyStackDeployAsync(target, images, Remaining, ct)
                : await ApplySwarmServicesAsync(target, images, Remaining, ct);

        foreach (var r in results)
            logger.LogInformation("Deployment result for {Target}/{Service}: {Success} ({Message})", target.Name, r.Service, r.Success, r.Message);
        return results;
    }

    // ---------------- compose ----------------

    private async Task<IReadOnlyList<ServiceApplyResult>> ApplyComposeAsync(
        TargetOptions t, IReadOnlyDictionary<string, string> images, Func<TimeSpan> remaining, CancellationToken ct)
    {
        var services = images.Keys.ToArray();

        if (remaining() <= TimeSpan.Zero) return FailAll(services, ApplyFailure.Timeout, "The deployment time limit has expired.");
        var pull = await docker.ComposePullAsync(t, services, remaining(), ct);
        if (!pull.Success) return FailAll(services, FailureOf(pull), Describe("docker compose pull failed", pull));

        if (remaining() <= TimeSpan.Zero) return FailAll(services, ApplyFailure.Timeout, "The deployment time limit has expired.");
        var up = await docker.ComposeUpAsync(t, services, remaining(), ct);
        if (!up.Success) return FailAll(services, FailureOf(up), Describe("docker compose up failed", up));

        var stability = TimeSpan.FromSeconds(options.Value.Deploy.StabilitySeconds);
        var tasks = services.Select(async service =>
        {
            try
            {
                if (t.IsOneShot(service)) return await WaitOneShotAsync(t, service, images[service], remaining, ct);

                var w = await ReadinessWaiter.WaitForContainersAsync(
                    c => docker.GetComposeContainersAsync(t, service, c), images[service],
                    remaining(), stability, PollInterval, ct);
                return new ServiceApplyResult(service, w.Failure, w.Message);
            }
            catch (DockerCommandException ex) { return new ServiceApplyResult(service, ApplyFailure.Failed, ex.Message); }
        });
        return await Task.WhenAll(tasks);
    }

    private async Task<ServiceApplyResult> WaitOneShotAsync(
        TargetOptions t, string service, string image, Func<TimeSpan> remaining, CancellationToken ct)
    {
        var w = await ReadinessWaiter.WaitForCompletionAsync(
            c => docker.GetComposeContainersAsync(t, service, c), image, remaining(), PollInterval, ct);
        if (w.Success || w.Container is null) return new ServiceApplyResult(service, w.Failure, w.Message);

        var logs = await docker.LogsAsync(w.Container, ct);
        if (!logs.Success)
        {
            logger.LogWarning("Failed to read logs of container {Container}: {Error}", w.Container.Id, Describe("docker logs failed", logs));
            return new ServiceApplyResult(service, w.Failure, w.Message);
        }
        // docker logs разделяет потоки; stderr последним, чтобы при обрезке остались ошибки.
        var output = OutputSanitizer.Prepare($"{logs.StdOut.Trim()}\n{logs.StdErr.Trim()}", [options.Value.Auth.Token]);
        return new ServiceApplyResult(service, w.Failure, output.Length == 0 ? w.Message : $"{w.Message} Container log: {output}");
    }

    /// <summary>Сервисы из списка, контейнеры которых ещё работают: `up` пересоздал бы их и оборвал задачу.</summary>
    public async Task<IReadOnlyList<string>> GetRunningAsync(TargetOptions t, IEnumerable<string> services, CancellationToken ct)
    {
        var running = new List<string>();
        foreach (var service in services)
            if ((await docker.GetComposeContainersAsync(t, service, ct)).Any(c => c.Status is "running" or "restarting" or "paused"))
                running.Add(service);
        return running;
    }

    // ---------------- swarm ----------------

    private async Task<IReadOnlyList<ServiceApplyResult>> ApplySwarmServicesAsync(
        TargetOptions t, IReadOnlyDictionary<string, string> images, Func<TimeSpan> remaining, CancellationToken ct)
    {
        var tasks = images.Select(async kv =>
        {
            var (service, image) = (kv.Key, kv.Value);
            var name = $"{t.StackName}_{service}";
            try
            {
                var before = await docker.GetServiceAsync(name, ct);
                if (before is null) return Missing(service, name);
                if (AlreadyDeployed(before, image)) return new ServiceApplyResult(service, ApplyFailure.None, "Service is already running with this image.");

                var upd = await docker.ServiceUpdateImageAsync(name, image, remaining(), ct);
                if (!upd.Success) return new ServiceApplyResult(service, FailureOf(upd), Describe("docker service update failed", upd));

                return await WaitSwarmAsync(service, name, before, remaining, ct);
            }
            catch (DockerCommandException ex) { return new ServiceApplyResult(service, ApplyFailure.Failed, ex.Message); }
        });
        return await Task.WhenAll(tasks);
    }

    /// <summary>Экспериментальный режим: `docker compose config | docker stack deploy -c -`.</summary>
    private async Task<IReadOnlyList<ServiceApplyResult>> ApplyStackDeployAsync(
        TargetOptions t, IReadOnlyDictionary<string, string> images, Func<TimeSpan> remaining, CancellationToken ct)
    {
        var services = images.Keys.ToArray();
        var before = new Dictionary<string, ServiceInfo>();
        try
        {
            foreach (var s in services)
            {
                var info = await docker.GetServiceAsync($"{t.StackName}_{s}", ct);
                if (info is null) return FailAll(services, ApplyFailure.Failed, Missing(s, $"{t.StackName}_{s}").Message);
                before[s] = info;
            }
        }
        catch (DockerCommandException ex) { return FailAll(services, ApplyFailure.Failed, ex.Message); }

        var render = await docker.ComposeConfigRenderAsync(t, ct);
        if (!render.Success) return FailAll(services, FailureOf(render), Describe("docker compose config failed", render));

        var deploy = await docker.StackDeployAsync(t.StackName!, render.StdOut, remaining(), ct);
        if (!deploy.Success) return FailAll(services, FailureOf(deploy), Describe("docker stack deploy failed", deploy));

        var tasks = services.Select(async s =>
        {
            try
            {
                if (AlreadyDeployed(before[s], images[s])) return new ServiceApplyResult(s, ApplyFailure.None, "Service is already running with this image.");
                return await WaitSwarmAsync(s, $"{t.StackName}_{s}", before[s], remaining, ct);
            }
            catch (DockerCommandException ex) { return new ServiceApplyResult(s, ApplyFailure.Failed, ex.Message); }
        });
        return await Task.WhenAll(tasks);
    }

    private async Task<ServiceApplyResult> WaitSwarmAsync(string service, string name, ServiceInfo before, Func<TimeSpan> remaining, CancellationToken ct)
    {
        var w = await ReadinessWaiter.WaitForSwarmUpdateAsync(
            c => docker.GetServiceAsync(name, c), before.UpdateStartedAt, remaining(), PollInterval, ct);
        return new ServiceApplyResult(service, w.Failure, w.Message);
    }

    // ---------------- helpers ----------------

    /// <summary>Swarm хранит образ как "name:tag@sha256:..."; сравниваем без digest.</summary>
    private static bool AlreadyDeployed(ServiceInfo info, string image) =>
        (info.Image ?? "").Split('@')[0] == image && info.UpdateState is not ("updating" or "rollback_started");

    private static ServiceApplyResult Missing(string service, string name) =>
        new(service, ApplyFailure.Failed, $"Service '{name}' was not found in Swarm (is the stack deployed?).");

    private static IReadOnlyList<ServiceApplyResult> FailAll(IEnumerable<string> services, ApplyFailure failure, string message) =>
        services.Select(s => new ServiceApplyResult(s, failure, message)).ToArray();

    private static ApplyFailure FailureOf(ProcessResult r) => r.TimedOut ? ApplyFailure.Timeout : ApplyFailure.Failed;

    private string Describe(string what, ProcessResult r)
    {
        var reason = r.TimedOut ? "timed out" : $"exit code {r.ExitCode}";
        var output = r.StdErr.Trim().Length > 0 ? r.StdErr : r.StdOut;
        return $"{what} ({reason}): {OutputSanitizer.Prepare(output, [options.Value.Auth.Token])}";
    }
}
