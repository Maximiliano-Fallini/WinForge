using System.Collections.Generic;
using System.Threading.Tasks;

namespace WHPO.Core.Services.Interfaces;

/// <summary>
/// Categoría del Liberador de espacio que la app puede ofrecer como check.
/// </summary>
public sealed record DiskCleanupCategory(string Id, string DisplayName);

/// <summary>
/// Integra el Liberador de espacio en disco de Windows (cleanmgr) para las
/// categorías que la app no limpia por su cuenta: paquetes de controladores,
/// definiciones viejas de Defender, Windows.old y registros de actualización.
///
/// Se usa un perfil propio de cleanmgr (/sageset y /sagerun con el mismo número)
/// para no pisar la configuración que el usuario tenga guardada en Windows.
/// Es limpieza de DISCO: no purga RAM ni reemplaza a CleanStandbyListAsync.
/// </summary>
public interface IDiskCleanupService
{
    /// <summary>
    /// Categorías principales que la app muestra con checks. Se filtran por las
    /// que existen en esta instalación de Windows.
    /// </summary>
    IReadOnlyList<DiskCleanupCategory> GetCategories();

    /// <summary>
    /// Limpia exactamente las categorías indicadas: escribe la selección en el
    /// perfil propio y ejecuta cleanmgr sin abrir el diálogo.
    /// </summary>
    Task<CommandResult> CleanCategoriesAsync(IReadOnlyCollection<string> categoryIds);

    /// <summary>
    /// True si el usuario ya eligió al menos una categoría con
    /// <see cref="OpenCategoryPickerAsync"/> (hay un StateFlags del perfil propio).
    /// </summary>
    bool HasSavedSelection();

    /// <summary>
    /// Abre el diálogo del Liberador de espacio con TODAS las categorías
    /// (incluidas las de sistema) para que el usuario elija qué limpiar.
    /// Espera a que cierre el diálogo.
    /// </summary>
    Task<CommandResult> OpenCategoryPickerAsync();

    /// <summary>
    /// Ejecuta la limpieza de las categorías que el usuario guardó en el perfil
    /// propio. Espera a que termine cleanmgr.
    /// </summary>
    Task<CommandResult> RunSelectedAsync();
}
