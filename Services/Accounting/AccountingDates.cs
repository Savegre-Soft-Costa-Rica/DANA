namespace Dana.Services.Accounting;

/// <summary>Fechas contables: un día de calendario de Costa Rica, guardado como medianoche UTC.</summary>
public static class AccountingDates
{
    // Costa Rica no tiene horario de verano: UTC-6 fijo.
    private static readonly TimeSpan CostaRica = TimeSpan.FromHours(-6);

    /// <summary>Día actual en Costa Rica.</summary>
    public static DateTime Today(DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var utc = now.Kind == DateTimeKind.Local ? now.ToUniversalTime() : DateTime.SpecifyKind(now, DateTimeKind.Utc);
        return DateTime.SpecifyKind((utc + CostaRica).Date, DateTimeKind.Utc);
    }

    /// <summary>Normaliza una fecha a día contable. Una fecha sin zona o local viene de un campo de fecha y se toma tal cual.
    /// Un instante UTC con hora se convierte a la hora de Costa Rica; a las 00:00 exactas ya es un día guardado.</summary>
    public static DateTime Day(DateTime d)
    {
        if (d.Kind != DateTimeKind.Utc) return DateTime.SpecifyKind(d.Date, DateTimeKind.Utc);
        if (d.TimeOfDay == TimeSpan.Zero) return d;
        return DateTime.SpecifyKind((d + CostaRica).Date, DateTimeKind.Utc);
    }
}
