namespace Dana.Tests;

/// <summary>Pruebas puras de la ventana de envío y de las reglas de salida de las secuencias.</summary>
public class SequenceSchedulerTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    [Fact]
    public void NextSendTime_InsideWindow_IsUnchanged()
    {
        var seq = new Sequence { WindowStartHour = 8, WindowEndHour = 17, WeekdaysOnly = true };
        var mon10 = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc); // lunes
        Assert.Equal(mon10, SequenceScheduler.NextSendTime(mon10, seq, Utc));
        Assert.True(SequenceScheduler.InWindow(mon10, seq, Utc));
    }

    [Fact]
    public void NextSendTime_BeforeAndAfterWindow_MovesToWindowStart()
    {
        var seq = new Sequence { WindowStartHour = 8, WindowEndHour = 17, WeekdaysOnly = true };
        Assert.Equal(new DateTime(2026, 12, 7, 8, 0, 0), SequenceScheduler.NextSendTime(new DateTime(2026, 12, 7, 6, 30, 0, DateTimeKind.Utc), seq, Utc));
        Assert.Equal(new DateTime(2026, 12, 8, 8, 0, 0), SequenceScheduler.NextSendTime(new DateTime(2026, 12, 7, 18, 0, 0, DateTimeKind.Utc), seq, Utc));
        Assert.False(SequenceScheduler.InWindow(new DateTime(2026, 12, 7, 18, 0, 0, DateTimeKind.Utc), seq, Utc));
    }

    [Fact]
    public void NextSendTime_Weekend_SkipsToMonday_UnlessAllowed()
    {
        var sat = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc); // sábado
        var weekdays = new Sequence { WindowStartHour = 8, WindowEndHour = 17, WeekdaysOnly = true };
        Assert.Equal(new DateTime(2026, 12, 14, 8, 0, 0), SequenceScheduler.NextSendTime(sat, weekdays, Utc));
        var always = new Sequence { WindowStartHour = 8, WindowEndHour = 17, WeekdaysOnly = false };
        Assert.Equal(sat, SequenceScheduler.NextSendTime(sat, always, Utc));
    }

    [Fact]
    public void NextSendTime_UsesLocalZone()
    {
        var cr = Dana.Services.Ai.RoutineScheduler.Zone("America/Costa_Rica"); // UTC-6
        var seq = new Sequence { WindowStartHour = 8, WindowEndHour = 17, WeekdaysOnly = true };
        // 12:00 UTC = 06:00 en Costa Rica → espera a las 08:00 locales (14:00 UTC)
        Assert.Equal(new DateTime(2026, 12, 7, 14, 0, 0), SequenceScheduler.NextSendTime(new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc), seq, cr));
    }

    [Fact]
    public void ExitReason_StopsOnExitStatusesAndClosedDeals()
    {
        var seq = new Sequence();
        Assert.Null(SequenceService.ExitReason(seq, new Lead { Status = LeadStatuses.New }));
        Assert.NotNull(SequenceService.ExitReason(seq, new Lead { Status = LeadStatuses.Qualified }));
        Assert.NotNull(SequenceService.ExitReason(seq, new Deal { ClosedAt = DateTime.UtcNow }));
        Assert.Null(SequenceService.ExitReason(new Sequence { ExitOnDealClosed = false }, new Deal { ClosedAt = DateTime.UtcNow }));
    }
}

/// <summary>Inscripción, aprobación, omisión y salida de las secuencias contra MongoDB.</summary>
[Collection("mongo")]
public class SequenceTests
{
    private readonly MongoFixture _f;
    public SequenceTests(MongoFixture f) { _f = f; }

    private async Task<Sequence> NewSequenceAsync(bool approval)
    {
        var seq = new Sequence
        {
            Name = "Prueba " + Guid.NewGuid().ToString("N")[..6], RequireApproval = approval, WeekdaysOnly = false, WindowStartHour = 0, WindowEndHour = 24,
            Steps = [new() { DelayDays = 0, Subject = "Hola {{nombre}}", Body = "Una idea para {{compañía}}" }, new() { DelayDays = 3, Subject = "Seguimiento", Body = "¿Lo vio?" }]
        };
        await _f.Get<SequenceService>().SaveAsync(seq);
        return seq;
    }

    [Fact]
    public async Task Enroll_Approve_Skip_AndExitOnQualified()
    {
        if (!_f.Available) return;
        var seqs = _f.Get<SequenceService>();
        var leads = _f.Get<LeadService>();
        var seq = await NewSequenceAsync(approval: true);
        var lead = new Lead { Title = "Seq lead", Name = "Ana", CompanyName = "Paz SA", Email = "ana@paz.com" };
        await leads.SaveAsync(lead, "Test");

        var r = await seqs.EnrollAsync(seq.Id!, "lead", lead.Id!, "Test");
        Assert.True(r.Ok, r.Message);
        Assert.False((await seqs.EnrollAsync(seq.Id!, "lead", lead.Id!, "Test")).Ok); // sin duplicados

        var noMail = new Lead { Title = "Sin correo" };
        await leads.SaveAsync(noMail, "Test");
        Assert.False((await seqs.EnrollAsync(seq.Id!, "lead", noMail.Id!, "Test")).Ok);

        await seqs.ProcessDueAsync(DateTime.UtcNow.AddMinutes(1));
        var e = (await seqs.GetEnrollmentAsync(r.Enrollment!.Id))!;
        Assert.Equal(EnrollmentStatuses.PendingApproval, e.Status);
        Assert.Equal("Hola Ana", e.PendingSubject);
        Assert.Equal("Una idea para Paz SA", e.PendingBody);

        await seqs.SkipAsync(e, "Test");
        e = (await seqs.GetEnrollmentAsync(e.Id))!;
        Assert.Equal(EnrollmentStatuses.Active, e.Status);
        Assert.Equal(1, e.StepIndex);
        Assert.True(e.NextRunAt > DateTime.UtcNow.AddDays(2.9));

        lead.Status = LeadStatuses.Qualified;
        await leads.SaveAsync(lead, "Test"); // dispara status_changed → sale de la secuencia
        e = (await seqs.GetEnrollmentAsync(e.Id))!;
        Assert.Equal(EnrollmentStatuses.Stopped, e.Status);
        Assert.Null(e.NextRunAt);
    }

    [Fact]
    public async Task WithoutSmtp_StaysActiveAndRetriesLater()
    {
        if (!_f.Available) return;
        var seqs = _f.Get<SequenceService>();
        var seq = await NewSequenceAsync(approval: false);
        var lead = new Lead { Title = "Seq sin smtp", Name = "Luis", Email = "luis@x.com" };
        await _f.Get<LeadService>().SaveAsync(lead, "Test");
        var r = await seqs.EnrollAsync(seq.Id!, "lead", lead.Id!, "Test");
        Assert.True(r.Ok, r.Message);

        var sent = await seqs.ProcessDueAsync(DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(0, sent);
        var e = (await seqs.GetEnrollmentAsync(r.Enrollment!.Id))!;
        Assert.Equal(EnrollmentStatuses.Active, e.Status);
        Assert.Equal(0, e.StepIndex);
        Assert.Contains("SMTP", e.LastError);
        Assert.True(e.NextRunAt > DateTime.UtcNow.AddMinutes(30));
    }

    [Fact]
    public async Task AgentTool_EnrollsByName_AndAutomationActionEnrolls()
    {
        if (!_f.Available) return;
        var seq = await NewSequenceAsync(approval: true);
        var lead = new Lead { Title = "Seq agente", Name = "Eva", Email = "eva@x.com" };
        await _f.Get<LeadService>().SaveAsync(lead, "Test");
        var input = System.Text.Json.JsonSerializer.SerializeToElement(new { secuencia = seq.Name, tipo = "lead", id = lead.Id });
        var res = await _f.Get<Dana.Services.Ai.AgentTools>().ExecuteAsync("secuencia_inscribir", input, "Test", allowWrites: true);
        Assert.False(res.IsError, res.Output);
        Assert.Single(await _f.Get<SequenceService>().GetForEntityAsync("lead", lead.Id!));

        var rule = new Automation
        {
            Name = "Auto secuencia", BoardKey = "leads", Trigger = new() { Type = TriggerTypes.Created },
            Actions = [new() { Type = ActionTypes.EnrollSequence, Params = new() { ["sequenceId"] = seq.Id! } }]
        };
        await _f.Get<AutomationService>().SaveAsync(rule);
        try
        {
            var auto = new Lead { Title = "Seq auto", Name = "Leo", Email = "leo@x.com" };
            await _f.Get<LeadService>().SaveAsync(auto, "Test");
            Assert.Single(await _f.Get<SequenceService>().GetForEntityAsync("lead", auto.Id!));
        }
        finally { await _f.Get<AutomationService>().DeleteAsync(rule.Id!); }
    }
}
