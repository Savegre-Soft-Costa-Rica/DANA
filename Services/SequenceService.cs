using Dana.Data;
using Dana.Models;
using MongoDB.Driver;

namespace Dana.Services;

/// <summary>Cálculo puro de la ventana de envío de las secuencias (probado por unidad).</summary>
public static class SequenceScheduler
{
    /// <summary>Primer instante (UTC) igual o posterior a <paramref name="candidateUtc"/> que cae dentro de la ventana de envío de la secuencia.</summary>
    public static DateTime NextSendTime(DateTime candidateUtc, Sequence seq, TimeZoneInfo tz)
    {
        var start = Math.Clamp(seq.WindowStartHour, 0, 23);
        var end = Math.Clamp(seq.WindowEndHour, start + 1, 24);
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(candidateUtc, DateTimeKind.Utc), tz);
        for (var i = 0; i < 8; i++)
        {
            var weekend = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            if (!(seq.WeekdaysOnly && weekend))
            {
                if (local.Hour < start) local = local.Date.AddHours(start);
                if (local.Hour >= start && local.Hour < end) return ToUtc(local, tz);
            }
            local = local.Date.AddDays(1).AddHours(start);
        }
        return candidateUtc;
    }

    public static bool InWindow(DateTime nowUtc, Sequence seq, TimeZoneInfo tz) => NextSendTime(nowUtc, seq, tz) <= nowUtc.AddSeconds(1);

    private static DateTime ToUtc(DateTime local, TimeZoneInfo tz)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (tz.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, tz);
    }
}

/// <summary>
/// Secuencias de seguimiento por correo: inscripción de registros, envío programado de cada paso (lo llama
/// <see cref="SequenceWorker"/> cada minuto), aprobación opcional y salida automática al responder/calificar.
/// </summary>
public class SequenceService
{
    public const string Actor = "Secuencia";
    private const int MaxFailures = 3;

    private readonly IRepository<Sequence> _sequences;
    private readonly IRepository<SequenceEnrollment> _enrollments;
    private readonly IServiceProvider _sp;
    private readonly ILogger<SequenceService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SequenceService(IRepository<Sequence> sequences, IRepository<SequenceEnrollment> enrollments, IServiceProvider sp, ILogger<SequenceService> logger)
    {
        _sequences = sequences; _enrollments = enrollments; _sp = sp; _logger = logger;
    }

    // ---------- secuencias ----------
    public async Task<List<Sequence>> GetAllAsync() => (await _sequences.GetAllAsync()).OrderBy(s => s.Name).ToList();
    public Task<Sequence?> GetAsync(string? id) => _sequences.GetByIdAsync(id);

    public async Task<Sequence?> FindByNameOrIdAsync(string? nameOrId)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        if (MongoDB.Bson.ObjectId.TryParse(nameOrId, out _)) { var s = await _sequences.GetByIdAsync(nameOrId); if (s is not null) return s; }
        return (await _sequences.GetAllAsync()).FirstOrDefault(s => s.Name.Equals(nameOrId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public async Task SaveAsync(Sequence s)
    {
        foreach (var st in s.Steps) st.DelayDays = Math.Max(0, st.DelayDays);
        if (s.Id is null) await _sequences.InsertAsync(s); else await _sequences.UpdateAsync(s);
    }

    /// <summary>Elimina la secuencia (a la papelera) y detiene sus inscripciones abiertas.</summary>
    public async Task DeleteAsync(string id, string actor)
    {
        foreach (var e in await _enrollments.FindAsync(e => e.SequenceId == id && e.Status != EnrollmentStatuses.Completed && e.Status != EnrollmentStatuses.Stopped))
            await StopAsync(e, "secuencia eliminada", actor);
        await _sequences.DeleteAsync(id, actor);
    }

    // ---------- inscripciones ----------
    public Task<List<SequenceEnrollment>> GetEnrollmentsAsync(string? sequenceId = null) =>
        string.IsNullOrEmpty(sequenceId) ? _enrollments.GetAllAsync() : _enrollments.FindAsync(e => e.SequenceId == sequenceId);

    public Task<List<SequenceEnrollment>> GetForEntityAsync(string entityType, string entityId) =>
        _enrollments.FindAsync(e => e.EntityType == entityType && e.EntityId == entityId);

    public Task<SequenceEnrollment?> GetEnrollmentAsync(string? id) => _enrollments.GetByIdAsync(id);

    public record EnrollResult(bool Ok, string Message, SequenceEnrollment? Enrollment = null);

    /// <summary>Inscribe un registro (lead | contact | deal) en la secuencia. No duplica inscripciones abiertas.</summary>
    public async Task<EnrollResult> EnrollAsync(string sequenceId, string entityType, string entityId, string actor)
    {
        var seq = await _sequences.GetByIdAsync(sequenceId);
        if (seq is null) return new(false, "La secuencia no existe.");
        if (seq.Steps.Count == 0) return new(false, $"La secuencia «{seq.Name}» no tiene pasos.");
        if (entityType is not ("lead" or "contact" or "deal")) return new(false, "Solo se pueden inscribir prospectos, contactos o negociaciones.");
        var item = await CrmEntities.LoadAsync(_sp, entityType, entityId);
        if (item is null) return new(false, "El registro no existe.");
        var title = CrmEntities.TitleOf(item);
        var exit = ExitReason(seq, item);
        if (exit is not null) return new(false, $"«{title}» no se inscribió: {exit}.");
        var email = await _sp.GetRequiredService<AutomationService>().EmailForAsync(item);
        if (string.IsNullOrWhiteSpace(email)) return new(false, $"«{title}» no tiene correo.");
        var open = await _enrollments.FindAsync(e => e.SequenceId == seq.Id && e.EntityType == entityType && e.EntityId == entityId
            && (e.Status == EnrollmentStatuses.Active || e.Status == EnrollmentStatuses.PendingApproval || e.Status == EnrollmentStatuses.Paused));
        if (open.Count > 0) return new(false, $"«{title}» ya está en la secuencia «{seq.Name}».", open[0]);

        var tz = await ZoneAsync();
        var enrollment = new SequenceEnrollment
        {
            SequenceId = seq.Id!, SequenceName = seq.Name, EntityType = entityType, EntityId = entityId, EntityTitle = title,
            Email = email, EnrolledBy = actor, CreatedBy = actor,
            NextRunAt = SequenceScheduler.NextSendTime(DateTime.UtcNow.AddDays(seq.Steps[0].DelayDays), seq, tz),
        };
        await _enrollments.InsertAsync(enrollment);
        seq.EnrolledCount++;
        await _sequences.UpdateAsync(seq);
        await LogAsync(enrollment, $"📨 Inscrito en la secuencia «{seq.Name}» ({seq.Steps.Count} correos)", actor);
        return new(true, $"«{title}» inscrito en «{seq.Name}».", enrollment);
    }

    public async Task StopAsync(SequenceEnrollment e, string reason, string actor)
    {
        if (!EnrollmentStatuses.IsOpen(e.Status)) return;
        e.Status = EnrollmentStatuses.Stopped; e.StopReason = reason; e.NextRunAt = null; e.PendingBody = e.PendingSubject = null;
        await _enrollments.UpdateAsync(e);
        await LogAsync(e, $"⏹ Salió de la secuencia «{e.SequenceName}»: {reason}", actor);
    }

    public async Task<int> StopForEntityAsync(string entityType, string entityId, string reason, string actor)
    {
        var n = 0;
        foreach (var e in (await GetForEntityAsync(entityType, entityId)).Where(e => EnrollmentStatuses.IsOpen(e.Status)))
        { await StopAsync(e, reason, actor); n++; }
        return n;
    }

    public async Task PauseAsync(SequenceEnrollment e)
    {
        if (e.Status != EnrollmentStatuses.Active) return;
        e.Status = EnrollmentStatuses.Paused; await _enrollments.UpdateAsync(e);
    }

    public async Task ResumeAsync(SequenceEnrollment e)
    {
        if (e.Status != EnrollmentStatuses.Paused) return;
        var seq = await _sequences.GetByIdAsync(e.SequenceId);
        e.Status = EnrollmentStatuses.Active;
        e.NextRunAt = seq is null ? DateTime.UtcNow : SequenceScheduler.NextSendTime(DateTime.UtcNow, seq, await ZoneAsync());
        await _enrollments.UpdateAsync(e);
    }

    /// <summary>Aprueba y envía el correo pendiente (con el texto editado, si se indica).</summary>
    public async Task<(bool Ok, string? Error)> ApproveAsync(SequenceEnrollment e, string? subject, string? body, string actor)
    {
        if (e.Status != EnrollmentStatuses.PendingApproval) return (false, "Este correo ya no está pendiente.");
        var seq = await _sequences.GetByIdAsync(e.SequenceId);
        if (seq is null) { await StopAsync(e, "secuencia eliminada", actor); return (false, "La secuencia ya no existe."); }
        var item = await CrmEntities.LoadAsync(_sp, e.EntityType, e.EntityId);
        if (item is null) { await StopAsync(e, "registro eliminado", actor); return (false, "El registro ya no existe."); }
        e.PendingSubject = string.IsNullOrWhiteSpace(subject) ? e.PendingSubject : subject;
        e.PendingBody = body ?? e.PendingBody;
        var sender = string.IsNullOrWhiteSpace(seq.SendAs) ? actor : seq.SendAs!;
        var (sent, error) = await SendAsync(seq, e, item, e.PendingSubject ?? "", e.PendingBody ?? "", sender);
        if (!sent) return (false, error);
        await AdvanceAsync(seq, e, await ZoneAsync());
        return (true, null);
    }

    /// <summary>Omite el correo pendiente y pasa al siguiente paso.</summary>
    public async Task SkipAsync(SequenceEnrollment e, string actor)
    {
        if (e.Status != EnrollmentStatuses.PendingApproval) return;
        var seq = await _sequences.GetByIdAsync(e.SequenceId);
        if (seq is null) { await StopAsync(e, "secuencia eliminada", actor); return; }
        await LogAsync(e, $"⏭ Se omitió el correo {e.StepIndex + 1} de la secuencia «{seq.Name}»", actor);
        await AdvanceAsync(seq, e, await ZoneAsync(), sent: false);
    }

    /// <summary>Saca de sus secuencias a un registro que ya no debe recibir correos (p. ej. prospecto calificado o negociación cerrada).</summary>
    public async Task CheckExitAsync(Entity item, string actor)
    {
        var type = CrmEntities.TypeOf(item);
        if (item.Id is null || type is not ("lead" or "contact" or "deal")) return;
        var open = (await GetForEntityAsync(type, item.Id)).Where(e => EnrollmentStatuses.IsOpen(e.Status)).ToList();
        foreach (var e in open)
        {
            var seq = await _sequences.GetByIdAsync(e.SequenceId);
            var reason = seq is null ? "secuencia eliminada" : ExitReason(seq, item);
            if (reason is not null) await StopAsync(e, reason, actor);
        }
    }

    // ---------- procesamiento ----------
    /// <summary>Envía (o deja por aprobar) los pasos que ya tocan. Devuelve cuántos correos se enviaron.</summary>
    public async Task<int> ProcessDueAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) return 0;
        try
        {
            var due = await _enrollments.Collection
                .Find(e => e.DeletedAt == null && e.Status == EnrollmentStatuses.Active && e.NextRunAt != null && e.NextRunAt <= nowUtc)
                .SortBy(e => e.NextRunAt).Limit(200).ToListAsync(ct);
            if (due.Count == 0) return 0;
            var tz = await ZoneAsync();
            var seqs = new Dictionary<string, Sequence?>();
            var sentTotal = 0;
            foreach (var e in due)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (!seqs.TryGetValue(e.SequenceId, out var seq)) seqs[e.SequenceId] = seq = await _sequences.GetByIdAsync(e.SequenceId);
                    if (await ProcessOneAsync(seq, e, nowUtc, tz)) sentTotal++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error procesando la inscripción {Id}", e.Id);
                    await FailAsync(e, ex.Message, nowUtc);
                }
            }
            return sentTotal;
        }
        finally { _gate.Release(); }
    }

    private async Task<bool> ProcessOneAsync(Sequence? seq, SequenceEnrollment e, DateTime nowUtc, TimeZoneInfo tz)
    {
        if (seq is null) { await StopAsync(e, "secuencia eliminada", Actor); return false; }
        if (!seq.IsEnabled) return false; // en espera hasta que se reactive
        if (e.StepIndex >= seq.Steps.Count) { await CompleteAsync(seq, e); return false; }
        if (!SequenceScheduler.InWindow(nowUtc, seq, tz))
        {
            e.NextRunAt = SequenceScheduler.NextSendTime(nowUtc, seq, tz);
            await _enrollments.UpdateAsync(e);
            return false;
        }
        var item = await CrmEntities.LoadAsync(_sp, e.EntityType, e.EntityId);
        if (item is null || item.IsArchived) { await StopAsync(e, item is null ? "registro eliminado" : "registro archivado", Actor); return false; }
        var exit = ExitReason(seq, item);
        if (exit is not null) { await StopAsync(e, exit, Actor); return false; }

        var automations = _sp.GetRequiredService<AutomationService>();
        var to = await automations.EmailForAsync(item);
        if (string.IsNullOrWhiteSpace(to)) { await StopAsync(e, "el registro ya no tiene correo", Actor); return false; }
        e.Email = to;

        var sender = string.IsNullOrWhiteSpace(seq.SendAs) ? Actor : seq.SendAs!;
        var (subject, body) = await RenderStepAsync(seq, seq.Steps[e.StepIndex], item);

        if (seq.RequireApproval)
        {
            e.Status = EnrollmentStatuses.PendingApproval; e.PendingSubject = subject; e.PendingBody = body; e.NextRunAt = null;
            await _enrollments.UpdateAsync(e);
            var who = CrmEntities.AssigneeOf(item) ?? seq.SendAs;
            if (!string.IsNullOrWhiteSpace(who))
                await _sp.GetRequiredService<NotificationService>().NotifyAsync(who, NotificationKinds.System,
                    $"📨 Correo {e.StepIndex + 1}/{seq.Steps.Count} de «{seq.Name}» para {e.EntityTitle} listo para aprobar", "secuencias?tab=aprobar", Actor);
            return false;
        }

        if (seq.DailyLimit > 0 && seq.SendCountDate.Date == nowUtc.Date && seq.SendCountToday >= seq.DailyLimit)
        {
            e.NextRunAt = SequenceScheduler.NextSendTime(nowUtc.Date.AddDays(1), seq, tz);
            await _enrollments.UpdateAsync(e);
            return false;
        }

        if (!await CanSendAsync(sender))
        {
            await FailAsync(e, "SMTP no configurado (Configuración → correo)", nowUtc, countFailure: false);
            return false;
        }

        var (sent, error) = await SendAsync(seq, e, item, subject, body, sender);
        if (!sent) { await FailAsync(e, error ?? "no se pudo enviar", nowUtc); return false; }
        await AdvanceAsync(seq, e, tz);
        return true;
    }

    private async Task<bool> CanSendAsync(string sender)
    {
        var email = _sp.GetRequiredService<EmailService>();
        return email.IsConfigured || await email.CanUserSendAsync(sender);
    }

    private async Task<(bool Sent, string? Error)> SendAsync(Sequence seq, SequenceEnrollment e, Entity item, string subject, string body, string sender)
    {
        var email = _sp.GetRequiredService<EmailService>();
        if (!await CanSendAsync(sender)) return (false, "SMTP no configurado");
        var (sent, error) = await email.SendAsync(e.Email!, subject, body, e.EntityType, e.EntityId, e.EntityTitle, sender);
        if (!sent) return (false, error ?? "no se pudo enviar");
        var today = DateTime.UtcNow.Date;
        if (seq.SendCountDate.Date != today) { seq.SendCountDate = today; seq.SendCountToday = 0; }
        seq.SendCountToday++; seq.SentCount++;
        await _sequences.UpdateAsync(seq);
        return (true, null);
    }

    private async Task AdvanceAsync(Sequence seq, SequenceEnrollment e, TimeZoneInfo tz, bool sent = true)
    {
        if (sent) { e.SentCount++; e.LastSentAt = DateTime.UtcNow; }
        e.StepIndex++; e.Failures = 0; e.LastError = null; e.PendingSubject = e.PendingBody = null;
        if (e.StepIndex >= seq.Steps.Count) { await CompleteAsync(seq, e); return; }
        e.Status = EnrollmentStatuses.Active;
        e.NextRunAt = SequenceScheduler.NextSendTime(DateTime.UtcNow.AddDays(seq.Steps[e.StepIndex].DelayDays), seq, tz);
        await _enrollments.UpdateAsync(e);
    }

    private async Task CompleteAsync(Sequence seq, SequenceEnrollment e)
    {
        e.Status = EnrollmentStatuses.Completed; e.NextRunAt = null; e.PendingSubject = e.PendingBody = null;
        await _enrollments.UpdateAsync(e);
        await LogAsync(e, $"✅ Terminó la secuencia «{seq.Name}» ({e.SentCount} correos enviados)", Actor);
    }

    private async Task FailAsync(SequenceEnrollment e, string error, DateTime nowUtc, bool countFailure = true)
    {
        e.LastError = error;
        if (countFailure) e.Failures++;
        if (e.Failures >= MaxFailures) { await StopAsync(e, $"falló {MaxFailures} veces: {error}", Actor); return; }
        e.NextRunAt = nowUtc.AddHours(1);
        await _enrollments.UpdateAsync(e);
    }

    /// <summary>Asunto y cuerpo del paso con los marcadores de las plantillas de correo ya reemplazados.</summary>
    public async Task<(string Subject, string Body)> RenderStepAsync(Sequence seq, SequenceStep step, Entity item)
    {
        var subject = step.Subject; var body = step.Body;
        if (!string.IsNullOrWhiteSpace(step.TemplateId))
        {
            var tpl = await _sp.GetRequiredService<EmailService>().GetTemplateAsync(step.TemplateId);
            if (tpl is not null) { subject = tpl.Subject; body = tpl.Body; }
        }
        var user = seq.SendAs;
        if (string.IsNullOrWhiteSpace(user)) user = CrmEntities.AssigneeOf(item);
        if (string.IsNullOrWhiteSpace(user)) user = (await _sp.GetRequiredService<SettingsService>().GetAsync()).CompanyName;
        var ctx = await _sp.GetRequiredService<AutomationService>().ContextForAsync(item, user!);
        return (EmailService.Render(subject, ctx), EmailService.Render(body, ctx));
    }

    /// <summary>Motivo por el que el registro ya no debe seguir en la secuencia, o null si puede seguir.</summary>
    public static string? ExitReason(Sequence seq, Entity item) => item switch
    {
        _ when item.DeletedAt is not null => "registro eliminado",
        Lead l when seq.ExitLeadStatuses.Contains(l.Status) => $"el prospecto pasó a «{LeadStatuses.Get(l.Status).Name}»",
        Deal d when seq.ExitOnDealClosed && d.ClosedAt is not null => "la negociación se cerró",
        _ => null
    };

    private async Task<TimeZoneInfo> ZoneAsync() =>
        Dana.Services.Ai.RoutineScheduler.Zone((await _sp.GetRequiredService<SettingsService>().GetAsync()).Ai.TimeZoneId);

    private Task LogAsync(SequenceEnrollment e, string text, string actor) =>
        _sp.GetRequiredService<ActivityService>().LogAsync(e.EntityType, e.EntityId, e.EntityTitle, ActivityKinds.System, text, actor);
}

/// <summary>Cada minuto envía los pasos de secuencia que ya tocan.</summary>
public class SequenceWorker : BackgroundService
{
    private readonly SequenceService _sequences;
    private readonly ILogger<SequenceWorker> _logger;
    public SequenceWorker(SequenceService sequences, ILogger<SequenceWorker> logger) { _sequences = sequences; _logger = logger; }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var sent = await _sequences.ProcessDueAsync(DateTime.UtcNow, ct);
                if (sent > 0) _logger.LogInformation("Secuencias: {Sent} correos enviados", sent);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _logger.LogError(ex, "Error en el worker de secuencias"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
