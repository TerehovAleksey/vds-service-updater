using System.Diagnostics;
using Microsoft.Extensions.Options;
using VdsServiceUpdater.Compose;
using VdsServiceUpdater.Docker;
using VdsServiceUpdater.Images;
using VdsServiceUpdater.Options;

namespace VdsServiceUpdater.Deploy;

/// <summary>
/// Полный сценарий деплоя. Образ уже проверен ImageRequestValidator.
/// 1) план без блокировок (какие цели и сервисы затронуты); 2) блокировка файлов (занято = 409);
/// 3) под блокировкой: перечитать, изменить YAML, бэкап, запись, `compose config`, применение, ожидание;
/// 4) при неудаче: восстановить файл и повторно применить прежние образы.
/// Одноразовые сервисы (OneShot) при неудаче не перезапускаются на прежнем образе: возвращается только тег.
/// Токен отмены должен быть токеном остановки приложения, а не запроса: обрыв клиента деплой не прерывает.
/// </summary>
public sealed class DeployOrchestrator(
    ComposeFileStore store, ServiceDeployer deployer, TargetLocks locks,
    IOptions<UpdaterOptions> options, ILogger<DeployOrchestrator> logger)
{
    private const string OneShotRestoredNote = " The previous image tag was restored; the one-shot service was not rerun.";
    private const string OneShotNotRestoredNote = " The previous image tag could not be restored; restore it manually before retrying.";

    public async Task<DeployOutcome> DeployAsync(ImageReference image, bool dryRun, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var cfg = options.Value.Deploy;
        var warnings = new List<string>();
        var reports = new List<ServiceReport>();
        var cleanup = new List<ImageCleanupReport>();
        var toExecute = new List<(TargetOptions Target, EditResult Edit)>();
        var anyMatch = false;

        // ---- 1. план (без блокировок) ----
        foreach (var t in options.Value.Targets)
        {
            FileSnapshot snap;
            try
            {
                snap = store.Read(t.File);
                ComposeFileScanner.Scan(snap.Text);
            }
            catch (ComposeFileException ex)
            {
                // Нечитаемая цель не должна ломать деплой в остальные.
                logger.LogWarning("Skipping target {Target}: {Reason}", t.Name, ex.Message);
                warnings.Add($"Target '{t.Name}' was skipped: {ex.Message}");
                continue;
            }

            EditResult edit;
            try { edit = ComposeImageEditor.Apply(snap.Text, image, t.Protected); }
            catch (ComposeFileException ex)
            {
                anyMatch = true;
                reports.Add(new ServiceReport(t.Name, "*", "failed", ex.Code, null, null, ex.Message));
                continue;
            }

            if (edit.Changes.Count == 0) continue;
            anyMatch = true;
            if (dryRun || !edit.HasUpdates) reports.AddRange(ToReports(t, edit, planned: dryRun));
            else toExecute.Add((t, edit));
        }

        if (!anyMatch)
            return Build(404, "error", "service_not_found",
                "No services using this image were found in the configured targets.", reports, warnings, clock);

        // ---- 2. блокировки ----
        var held = new List<IDisposable>();
        try
        {
            foreach (var (t, _) in toExecute)
            {
                var l = locks.TryAcquire(t.File);
                if (l is null)
                    return Build(409, "error", "deploy_in_progress",
                        $"Another deployment is already in progress for target '{t.Name}'.", [], warnings, clock);
                held.Add(l);
            }

            // Проверяем все цели до изменения первой: `up` пересоздал бы работающий контейнер и оборвал задачу.
            foreach (var (t, edit) in toExecute)
            {
                var oneShot = edit.Changes.Where(c => c.Outcome == ServiceOutcome.Updated && t.IsOneShot(c.Service)).Select(c => c.Service).ToList();
                if (oneShot.Count == 0) continue;

                IReadOnlyList<string> running;
                try { running = await deployer.GetRunningAsync(t, oneShot, ct); }
                catch (DockerCommandException ex)
                {
                    var reason = OutputSanitizer.Prepare(ex.Message, [options.Value.Auth.Token]);
                    logger.LogError("Failed to check one-shot services of target {Target}: {Reason}", t.Name, reason);
                    return Build(500, "error", "one_shot_check_failed",
                        $"Could not check whether one-shot services of target '{t.Name}' are running; nothing was changed. {reason}", [], warnings, clock);
                }
                if (running.Count > 0)
                    return Build(409, "error", "one_shot_running",
                        $"One-shot service '{running[0]}' of target '{t.Name}' is still running. Retry after it completes.", [], warnings, clock);
            }

            // ---- 3. выполнение ----
            var budget = TimeSpan.FromSeconds(cfg.WaitTimeoutSeconds);
            TimeSpan Remaining() => budget - clock.Elapsed;
            foreach (var (t, _) in toExecute)
                reports.AddRange(await ExecuteTargetAsync(t, image, Remaining, cleanup, ct));
        }
        finally
        {
            foreach (var h in held) h.Dispose();
        }

        var (http, status, code, message) = Classify(reports, dryRun);
        return Build(http, status, code, message, reports, warnings, clock, cleanup);
    }

    private async Task<List<ServiceReport>> ExecuteTargetAsync(TargetOptions t, ImageReference image, Func<TimeSpan> remaining,
        List<ImageCleanupReport> cleanup, CancellationToken ct)
    {
        var cfg = options.Value.Deploy;
        string? backup = null;
        List<ServiceReport> reports = [];

        try
        {
            var snap = store.Read(t.File); // под блокировкой: актуальное содержимое
            var edit = ComposeImageEditor.Apply(snap.Text, image, t.Protected);
            reports = ToReports(t, edit, planned: false);

            var updated = edit.Changes.Where(c => c.Outcome == ServiceOutcome.Updated).ToList();
            if (updated.Count == 0) return reports; // изменилось между планом и блокировкой

            var newImages = updated.ToDictionary(c => c.Service, c => c.NewImage);

            backup = store.Backup(t.Name, t.File);
            store.WriteAtomic(t.File, edit.Content, snap.HasBom, snap.Sha256);
            logger.LogInformation("Updated file {File}; backup: {Backup}", t.File, backup);

            var (valid, validationMessage) = await deployer.ValidateFileAsync(t, ct);
            if (!valid)
            {
                store.Restore(backup, t.File);
                FailAll(reports, updated, "compose_config_invalid", validationMessage, "failed");
                return reports;
            }

            if (remaining() <= TimeSpan.Zero)
            {
                store.Restore(backup, t.File);
                FailAll(reports, updated, "timeout", "The deployment time limit has expired.", "failed");
                return reports;
            }

            var results = await deployer.ApplyAsync(t, newImages, remaining(), ct);
            if (results.All(r => r.Success))
            {
                if (t.CleanupOldImagesAfterSuccess)
                    await CleanupImagesAsync(t, updated.Select(c => c.PreviousImage), cleanup, ct);
                return reports;
            }

            foreach (var r in results.Where(r => !r.Success))
                Mark(reports, r.Service, x => x with { Status = "failed", Code = CodeOf(r.Failure), Message = r.Message });

            var failedServices = results.Where(r => !r.Success).Select(r => r.Service).ToHashSet();
            var oneShot = updated.Where(c => t.IsOneShot(c.Service)).ToList();
            var regular = updated.Except(oneShot).ToList();
            var failedOneShot = oneShot.Where(c => failedServices.Contains(c.Service)).ToList();

            if (!cfg.RollbackOnFailure)
            {
                // Тег упавшей одноразовой задачи возвращаем всегда: иначе повтор запроса ответит unchanged и не запустит её.
                if (failedOneShot.Count > 0)
                {
                    var restored = TryRestoreTags(t, image, snap, edit, failedOneShot);
                    foreach (var c in failedOneShot)
                        Mark(reports, c.Service, x => x with { Message = x.Message + (restored ? OneShotRestoredNote : OneShotNotRestoredNote) });
                }
                return reports;
            }

            // ---- 4. откат: файл + прежние образы (одноразовые сервисы не запускаем) ----
            logger.LogWarning("Deployment to {Target} failed; rolling back to the previous images", t.Name);
            store.Restore(backup, t.File);
            foreach (var c in oneShot)
                Mark(reports, c.Service, x => failedServices.Contains(c.Service)
                    ? x with { Message = x.Message + OneShotRestoredNote }
                    : x with { Status = "rolled_back", Message = "The previous image tag was restored; the work completed by the one-shot service was not undone." });

            var oldImages = regular.ToDictionary(c => c.Service, c => c.PreviousImage);
            var rollback = (await deployer.ApplyAsync(t, oldImages, TimeSpan.FromSeconds(cfg.WaitTimeoutSeconds), ct))
                .ToDictionary(r => r.Service);

            foreach (var c in regular)
            {
                var ok = rollback.TryGetValue(c.Service, out var rr) && rr.Success;
                if (!ok) logger.LogError("Rollback failed for service {Target}/{Service}: {Message}", t.Name, c.Service, rr?.Message);
                Mark(reports, c.Service, x => x with
                {
                    Status = ok ? "rolled_back" : "rollback_failed",
                    Message = ok ? x.Message ?? "Rolled back with the other services in the target." : $"Rollback failed: {rr?.Message}"
                });
            }
            // Новый образ у всех сервисов запроса один; если его держит завершённый одноразовый контейнер, не удаляем.
            if (t.CleanupNewImagesAfterRollback && oneShot.Count == 0 && regular.All(c => rollback.TryGetValue(c.Service, out var rr) && rr.Success))
                await CleanupImagesAsync(t, regular.Select(c => c.NewImage), cleanup, ct);
            return reports;
        }
        catch (OperationCanceledException)
        {
            TryRestore(backup, t.File); // приложение останавливается: хотя бы не оставляем файл изменённым
            throw;
        }
        catch (ComposeFileException ex)
        {
            TryRestore(backup, t.File);
            return [new ServiceReport(t.Name, "*", "failed", ex.Code, null, null, ex.Message)];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error deploying to {Target}", t.Name);
            TryRestore(backup, t.File);
            return [new ServiceReport(t.Name, "*", "failed", "internal_error", null, null, ex.Message)];
        }
    }

    // ---------------- helpers ----------------

    private async Task CleanupImagesAsync(TargetOptions target, IEnumerable<string> images,
        List<ImageCleanupReport> cleanup, CancellationToken ct)
    {
        foreach (var image in images.Distinct(StringComparer.Ordinal))
        {
            try
            {
                var (success, error) = await deployer.RemoveImageAsync(image, ct);
                cleanup.Add(new ImageCleanupReport(target.Name, image, true, success, error));
                if (!success)
                    logger.LogWarning("Failed to remove image {Image} from target {Target}: {Error}", image, target.Name, error);
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException && ct.IsCancellationRequested)
                    throw;
                var error = OutputSanitizer.Prepare(ex.Message, [options.Value.Auth.Token]);
                cleanup.Add(new ImageCleanupReport(target.Name, image, true, false, error));
                logger.LogWarning("Failed to remove image {Image} from target {Target}: {Error}", image, target.Name, error);
            }
        }
    }

    /// <summary>Возвращает прежние теги только указанным сервисам, остальные правки файла сохраняет.</summary>
    private bool TryRestoreTags(TargetOptions t, ImageReference image, FileSnapshot original, EditResult edit, IReadOnlyList<ServiceChange> services)
    {
        try
        {
            var current = store.Read(t.File);
            if (current.Text != edit.Content)
                throw new ComposeFileException("file_changed", $"File {t.File} changed during deployment.");
            // Та же правка исходного файла, но без указанных сервисов.
            var partial = ComposeImageEditor.Apply(original.Text, image, [.. t.Protected, .. services.Select(c => c.Service)]);
            store.WriteAtomic(t.File, partial.Content, original.HasBom, current.Sha256);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to restore one-shot image tags in {File}. Restore them manually.", t.File);
            return false;
        }
    }

    private void TryRestore(string? backup, string file)
    {
        if (backup is null) return;
        try { store.Restore(backup, file); }
        catch (Exception ex) { logger.LogError(ex, "Failed to restore {File} from {Backup}. Restore it manually.", file, backup); }
    }

    private static List<ServiceReport> ToReports(TargetOptions t, EditResult edit, bool planned) =>
        edit.Changes.Select(c => c.Outcome switch
        {
            ServiceOutcome.Updated => new ServiceReport(t.Name, c.Service, planned ? "planned" : "updated", null, c.PreviousImage, c.NewImage, null),
            ServiceOutcome.Unchanged => new ServiceReport(t.Name, c.Service, "unchanged", null, c.PreviousImage, c.NewImage, null),
            ServiceOutcome.SkippedProtected => new ServiceReport(t.Name, c.Service, "skipped", "protected", c.PreviousImage, null, "Service is protected from updates."),
            ServiceOutcome.SkippedVariable => new ServiceReport(t.Name, c.Service, "skipped", "image_uses_variable", c.PreviousImage, null, "image: uses a variable and cannot be updated automatically."),
            _ => new ServiceReport(t.Name, c.Service, "skipped", "pinned_by_digest", c.PreviousImage, null, "Image is pinned by digest.")
        }).ToList();

    private static void FailAll(List<ServiceReport> reports, IEnumerable<ServiceChange> updated, string code, string message, string status)
    {
        foreach (var c in updated)
            Mark(reports, c.Service, x => x with { Status = status, Code = code, Message = message });
    }

    private static void Mark(List<ServiceReport> reports, string service, Func<ServiceReport, ServiceReport> change)
    {
        var i = reports.FindIndex(r => r.Service == service);
        if (i >= 0) reports[i] = change(reports[i]);
    }

    private static string CodeOf(ApplyFailure failure) => failure switch
    {
        ApplyFailure.Timeout => "timeout",
        ApplyFailure.OneShotFailed => "one_shot_failed",
        _ => "apply_failed"
    };

    private static (int Http, string Status, string? Code, string? Message) Classify(IReadOnlyList<ServiceReport> reports, bool dryRun)
    {
        var failed = reports.Where(r => r.Status is "failed" or "rolled_back" or "rollback_failed").ToList();
        if (failed.Count > 0)
        {
            // Сообщение берём у сервиса-причины; у откаченных «за компанию» нет Code.
            string? MessageOf(Func<ServiceReport, bool> cause) =>
                failed.Where(cause).Concat(failed.Where(r => r.Code is not null)).Concat(failed)
                    .Select(r => r.Message).FirstOrDefault(m => !string.IsNullOrEmpty(m));
            if (failed.Any(r => r.Status == "rollback_failed"))
                return (500, "failed", "rollback_failed", "Deployment failed and rollback also failed; manual intervention is required. " + MessageOf(r => r.Status == "rollback_failed"));
            if (failed.All(r => r.Code == "unsupported_format"))
                return (422, "failed", "unsupported_format", MessageOf(_ => true));
            if (failed.Any(r => r.Code == "one_shot_failed"))
                return (500, "failed", "one_shot_failed", MessageOf(r => r.Code == "one_shot_failed"));
            if (failed.Any(r => r.Code == "timeout"))
                return (504, "failed", "timeout", MessageOf(r => r.Code == "timeout"));
            return (500, "failed", "deploy_failed", MessageOf(r => r.Code is not null));
        }

        if (!reports.Any(r => r.Status is "updated" or "unchanged" or "planned"))
        {
            if (reports.Any(r => r.Code == "image_uses_variable"))
                return (422, "error", "image_uses_variable", "image: uses an environment variable and cannot be updated automatically.");
            if (reports.Any(r => r.Code == "pinned_by_digest"))
                return (422, "error", "pinned_by_digest", "Image is pinned by digest and cannot be updated automatically.");
            return (403, "error", "service_protected", "All matching services are protected from updates.");
        }

        var status = dryRun ? "dry_run" : reports.Any(r => r.Status == "updated") ? "updated" : "unchanged";
        return (200, status, null, null);
    }

    private static DeployOutcome Build(int http, string status, string? code, string? message,
        IReadOnlyList<ServiceReport> reports, List<string> warnings, Stopwatch clock,
        IReadOnlyList<ImageCleanupReport>? cleanup = null) =>
        new(http, new DeployResponse(status, code, message, reports, warnings.Count > 0 ? warnings : null,
            clock.ElapsedMilliseconds, cleanup is { Count: > 0 } ? cleanup : null));
}
