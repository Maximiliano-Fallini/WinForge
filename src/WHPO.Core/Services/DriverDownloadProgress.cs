using System;

namespace WHPO.Core.Services;

/// <summary>
/// Avance de la descarga de un driver: bytes recibidos y peso total del paquete.
/// Con <paramref name="Completed"/> en true la descarga terminó y empieza la instalación.
/// </summary>
public sealed record DriverDownloadProgress(long BytesRead, long TotalBytes, bool Completed = false)
{
    /// <summary>Porcentaje de descarga (0 a 100). Si no hay Content-Length queda en 0.</summary>
    public int Percent => TotalBytes > 0
        ? (int)Math.Min(100, BytesRead * 100 / TotalBytes)
        : 0;
}
