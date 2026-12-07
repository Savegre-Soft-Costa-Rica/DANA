using System.ComponentModel.DataAnnotations;

namespace Dana.Models;

/// <summary>Un paso de una secuencia: espera N días desde el paso anterior (o desde la inscripción) y envía un correo.</summary>
public class SequenceStep
{
    /// <summary>Días de espera antes de este paso (0 = en cuanto toque la ventana de envío).</summary>
    public int DelayDays { get; set; } = 3;
    /// <summary>Plantilla de correo a usar; si está vacía se usan <see cref="Subject"/> y <see cref="Body"/>.</summary>
    public string? TemplateId { get; set; }
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
}

/// <summary>
/// Secuencia de seguimiento por correo (cadencia): una serie de correos espaciados en el tiempo que se envían
/// solos a cada prospecto, contacto o negociación inscrita hasta que termine, responda (cambio de estado) o se detenga.
/// </summary>
public class Sequence : Entity
{
    [Required(ErrorMessage = "El nombre es obligatorio")]
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsEnabled { get; set; } = true;
    public List<SequenceStep> Steps { get; set; } = new();

    /// <summary>Si está activo, cada correo queda pendiente de aprobación (se avisa al responsable) en vez de enviarse solo.</summary>
    public bool RequireApproval { get; set; }
    /// <summary>Usuario remitente (usa su SMTP personal si lo tiene; si no, el SMTP global). Vacío = SMTP global.</summary>
    public string? SendAs { get; set; }
    /// <summary>Ventana de envío en hora local (zona de Configuración → IA). Fuera de ella el correo espera.</summary>
    public int WindowStartHour { get; set; } = 8;
    public int WindowEndHour { get; set; } = 17;
    public bool WeekdaysOnly { get; set; } = true;
    /// <summary>Tope de correos por día para esta secuencia (0 = sin tope).</summary>
    public int DailyLimit { get; set; } = 50;

    /// <summary>Estados de prospecto que sacan al prospecto de la secuencia (p. ej. respondió y lo calificaron).</summary>
    public List<string> ExitLeadStatuses { get; set; } = [LeadStatuses.Qualified, LeadStatuses.Junk, LeadStatuses.Converted];
    /// <summary>Sacar a la negociación de la secuencia cuando se cierra (ganada o perdida).</summary>
    public bool ExitOnDealClosed { get; set; } = true;

    // Estadísticas
    public int EnrolledCount { get; set; }
    public int SentCount { get; set; }
    public DateTime SendCountDate { get; set; }
    public int SendCountToday { get; set; }
}

public static class EnrollmentStatuses
{
    public const string Active = "active";
    public const string PendingApproval = "pending_approval";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Stopped = "stopped";

    public static readonly (string Id, string Name, string Color)[] All =
    [
        (Active, "Activa", "#0073ea"),
        (PendingApproval, "Por aprobar", "#fdab3d"),
        (Paused, "En pausa", "#8b8fa0"),
        (Completed, "Terminada", "#00c875"),
        (Stopped, "Detenida", "#e2445c"),
    ];

    public static (string Id, string Name, string Color) Get(string id) => All.FirstOrDefault(s => s.Id == id) is { Id: not null } s ? s : All[0];
    public static bool IsOpen(string id) => id is Active or PendingApproval or Paused;
}

/// <summary>Inscripción de un registro (prospecto, contacto o negociación) en una secuencia.</summary>
public class SequenceEnrollment : Entity
{
    public string SequenceId { get; set; } = "";
    public string SequenceName { get; set; } = "";
    /// <summary>lead | contact | deal</summary>
    public string EntityType { get; set; } = "lead";
    public string EntityId { get; set; } = "";
    public string EntityTitle { get; set; } = "";
    public string? Email { get; set; }
    public string Status { get; set; } = EnrollmentStatuses.Active;
    /// <summary>Índice del próximo paso a enviar.</summary>
    public int StepIndex { get; set; }
    public DateTime? NextRunAt { get; set; }
    public DateTime? LastSentAt { get; set; }
    public int SentCount { get; set; }
    public int Failures { get; set; }
    public string? LastError { get; set; }
    public string? StopReason { get; set; }
    public string? EnrolledBy { get; set; }

    /// <summary>Correo ya preparado esperando aprobación (modo con aprobación).</summary>
    public string? PendingSubject { get; set; }
    public string? PendingBody { get; set; }
}
