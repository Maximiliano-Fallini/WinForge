using System;
using System.Collections.Generic;

namespace WinForge.Component.Benchmark.Metrics;

/// <summary>
/// Estado de core parking durante la corrida. Windows puede estacionar (apagar) procesadores
/// lógicos cuando no los necesita; si eso pasa mientras corre la escena, el resultado mide menos
/// núcleos de los que el equipo tiene. Se muestrea el contador "Parking Status" del sistema
/// (el mismo que usa la pestaña Núcleos de la app) y se guarda el resumen en el informe.
/// </summary>
public sealed class CoreParkingSummary
{
    /// <summary>True si la detección se hizo en esta corrida (informes viejos no la tienen).</summary>
    public bool Checked { get; set; }

    /// <summary>True si el contador de parking se pudo leer durante la corrida.</summary>
    public bool Available { get; set; }

    public int Samples { get; set; }
    public int LogicalProcessors { get; set; }
    public int MaxParked { get; set; }
    public int MinParked { get; set; }
    public double AverageParked { get; set; }

    /// <summary>Muestras en las que hubo al menos un procesador lógico estacionado.</summary>
    public int SamplesWithParking { get; set; }

    /// <summary>Se detectó core parking: alguna lectura tuvo al menos un núcleo estacionado.</summary>
    public bool Detected => Samples > 0 && MaxParked > 0;

    public double ParkedSamplesPercent => Samples > 0 ? 100.0 * SamplesWithParking / Samples : 0;

    /// <summary>
    /// Arma el resumen a partir de las lecturas de la corrida (una por procesador lógico, true =
    /// estacionado). <paramref name="checkedRun"/> distingue "no se buscó" de "se buscó y no se
    /// pudo leer".
    /// </summary>
    public static CoreParkingSummary Compute(IReadOnlyList<bool[]>? readings, bool checkedRun)
    {
        if (!checkedRun) return new CoreParkingSummary();
        if (readings == null || readings.Count == 0)
            return new CoreParkingSummary { Checked = true, Available = false };

        int logical = 0, max = 0, min = int.MaxValue, withParking = 0, valid = 0;
        long totalParked = 0;
        foreach (var reading in readings)
        {
            if (reading == null || reading.Length == 0) continue;
            int parked = 0;
            foreach (bool value in reading)
                if (value) parked++;
            valid++;
            if (reading.Length > logical) logical = reading.Length;
            if (parked > max) max = parked;
            if (parked < min) min = parked;
            if (parked > 0) withParking++;
            totalParked += parked;
        }

        if (valid == 0)
            return new CoreParkingSummary { Checked = true, Available = false };

        return new CoreParkingSummary
        {
            Checked = true,
            Available = true,
            Samples = valid,
            LogicalProcessors = logical,
            MaxParked = max,
            MinParked = min,
            AverageParked = (double)totalParked / valid,
            SamplesWithParking = withParking
        };
    }
}
