using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Extensions.DependencyInjection;
using WHPO.Core.Services.Interfaces;

namespace WHPO_UI.Views.Pages;

public sealed partial class SistemaPage : Page, IBackgroundPausable
{
    private readonly ISystemInfoService _systemInfoService;
    private readonly ILoggingService _loggingService;
    private readonly IPawnIoService _pawnIoService;
    private readonly INavigationService _navigationService;
    private DateTime _lastCpuDriverBadgeCheckUtc;
    private bool _dataLoaded;
    private bool _monitoringActive;
    private long _totalStorage;
    private string _cpuCoresText = "--";

    // Valores crudos para poder re-traducir los textos compuestos al cambiar de idioma
    // (núcleos/hilos, canal de RAM, "usados", "Libre:"). El canal llega de Core en
    // inglés crudo ("Dual Channel"); se traduce al vuelo, no se traduce en Core.
    private int _cpuPhysicalCores;
    private int _cpuLogicalProcessors;
    private double _cpuFrequencyMhz;
    private string _ramChannelModeRaw = "";
    private int _ramSpeedMHz;
    private long _ramUsedBytes;
    private long _storageFreeBytes;

    // GPUs de la card de Sistema (para el desplegable multi-GPU) y flag para no
    // reaccionar a SelectionChanged mientras se llena el ComboBox.
    private List<GpuInfo>? _gpus;

    // El skeleton debe permanecer visible un mínimo de tiempo para que el
    // efecto de carga se aprecie, aunque los datos lleguen en milisegundos.
    private static readonly System.Diagnostics.Stopwatch SkeletonWatch = System.Diagnostics.Stopwatch.StartNew();
    private const int MinSkeletonVisibleMs = 550;

    // Estado de seguridad del firmware (TPM / Secure Boot / IOMMU / VBS) para poder
    // re-aplicarlo al cambiar de idioma. -1 en VbsStatus = dato desconocido (WMI no
    // disponible), para no mostrar "Desactivado" sin datos.
    private SecurityFeatures _securityFeatures = new(false, false, "", false, false, false, -1, false, false);
    private string _cpuVendor = "";

    public SistemaPage()
    {
        try
        {
            InitializeComponent();
            this.NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Enabled;
            _systemInfoService = App.Services.GetRequiredService<ISystemInfoService>();
            _loggingService = App.Services.GetRequiredService<ILoggingService>();
            _pawnIoService = App.Services.GetRequiredService<IPawnIoService>();
            _navigationService = App.Services.GetRequiredService<INavigationService>();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;

            // Al cambiar de idioma, re-aplicar los estados de seguridad (la página
            // usa caché de navegación, así que se suscribe una sola vez).
            I18n.LanguageChanged += OnLanguageChanged;

            // La badge depende del driver, no de la carga de datos: se resuelve ya
            // para que no parpadee cuando termine el skeleton.
            UpdateCpuDriverBadge();
        }
        catch (Exception ex)
        {
            if (DebugText != null)
                DebugText.Text = $"Error init: {ex.Message}";
            try { _loggingService?.LogError($"Error en constructor SistemaPage: {ex}", ex); } catch { }
            // Sin logging service no hay registro: dejar constancia directa en
            // errors.log para que un fallo del constructor no sea invisible.
            try
            {
                var errLog = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WHPO", "errors.log");
                System.IO.File.AppendAllText(errLog, $"[{DateTime.Now:O}] SistemaPage ctor: {ex}{Environment.NewLine}");
            }
            catch { }
        }
    }

    private bool _isActive;
    // Ventana oculta en la bandeja (IBackgroundPausable): mientras esté en true no se
    // reenciende el monitoreo, aunque la página siga siendo la activa.
    private bool _pausedByTray;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_dataLoaded) return;
        try
        {
            StartSkeletonPulse();
            await LoadInitialDataAsync();
            _dataLoaded = true;
            // La carga es async: si el usuario ya navegó a otra página, NO arrancar
            // el monitor acá (lo dejaba corriendo en la página oculta, ~1% de CPU
            // constante con el WMI de GPU/discos/red detrás de cualquier página).
            if (_isActive)
                StartMonitoring();
        }
        catch (Exception ex)
        {
            RevealAllCards();
            DebugText.Visibility = Visibility.Visible;
            DebugText.Text = $"Error: {ex.Message}";
            try { _loggingService.LogError($"Error en OnLoaded SistemaPage: {ex}", ex); } catch { }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isActive = false;
        StopMonitoring();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _isActive = true;
        // Al volver de Configuración → Drivers, el driver pudo haberse instalado o
        // quitado: la badge se recalcula antes de que el usuario mire la card.
        UpdateCpuDriverBadge();
        StartMonitoring();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _isActive = false;
        StopMonitoring();
    }

    private async Task LoadInitialDataAsync()
    {
        // TODAS las lecturas en paralelo: son independientes entre sí (WMI, registro,
        // GlobalMemoryStatusEx) y así la página tarda lo que la más lenta y no la suma.
        // Y como ninguna card se revela hasta que hay datos de todas (ver el final),
        // no queda una card en skeleton —oscura— al lado de otra ya cargada: eso era lo
        // que hacía que "algunas cards se vieran más oscuras que otras", y qué card
        // quedaba atrás dependía de qué lectura tardara más en cada arranque.
        _loggingService.LogInfo("SistemaPage: leyendo CPU, RAM, GPU, discos, placa base, BIOS, seguridad y SO...");
        var cpuTask = Task.Run(() => _systemInfoService.GetCpuInfo());
        var memTask = Task.Run(() => _systemInfoService.GetMemoryInfo());
        var modulesTask = Task.Run(() => _systemInfoService.GetMemoryModuleInfo());
        var gpuTask = Task.Run(() => _systemInfoService.GetGpuInfo());
        var diskTask = Task.Run(() => _systemInfoService.GetDiskInfo());
        var boardTask = Task.Run(() => _systemInfoService.GetBoardInfo());
        var biosTask = Task.Run(() => _systemInfoService.GetBiosInfo());
        var securityTask = Task.Run(() => _systemInfoService.GetSecurityFeatures());
        var osTask = Task.Run(() => _systemInfoService.GetOsInfo());
        await Task.WhenAll(cpuTask, memTask, modulesTask, gpuTask, diskTask,
                           boardTask, biosTask, securityTask, osTask);

        // CPU + características
        var cpuInfo = await cpuTask;
        _loggingService.LogInfo($"SistemaPage: CPU obtenida: {cpuInfo.Name}");

        CpuNameText.Text = cpuInfo.Name.Trim();
        SetCpuLogo(cpuInfo.Name);

        // Vendor para la card de IOMMU (VT-d en Intel, AMD-Vi en AMD).
        var cpuNameUpper = cpuInfo.Name.ToUpperInvariant();
        _cpuVendor = cpuNameUpper.Contains("AMD") ? "AMD-Vi"
            : cpuNameUpper.Contains("INTEL") ? "Intel VT-d" : "";

        _cpuPhysicalCores = cpuInfo.PhysicalCores;
        _cpuLogicalProcessors = cpuInfo.LogicalProcessors;
        _cpuFrequencyMhz = cpuInfo.CurrentFrequencyMHz;
        _cpuCoresText = I18n.T("{0} núcleos / {1} hilos", cpuInfo.PhysicalCores, cpuInfo.LogicalProcessors);
        CpuDetailsText.Text = $"{FormatFrequency(cpuInfo.CurrentFrequencyMHz)} · {_cpuCoresText}";

        // RAM
        var memInfo = await memTask;
        _loggingService.LogInfo($"SistemaPage: RAM obtenida: {FormatBytes(memInfo.TotalBytes)}");
        RamTotalText.Text = FormatBytes(memInfo.TotalBytes);
        RamUsageText.Text = $"{memInfo.UsagePercent:F1}%";
        RamUsageBar.Value = Math.Max(0, Math.Min(100, memInfo.UsagePercent));
        _ramUsedBytes = memInfo.UsedBytes;
        RamUsedText.Text = I18n.T("· {0} usados", FormatBytes(memInfo.UsedBytes));
        var moduleInfo = await modulesTask;
        _ramChannelModeRaw = moduleInfo.ChannelMode; // crudo de Core ("Dual Channel"…): se traduce al vuelo
        _ramSpeedMHz = moduleInfo.SpeedMHz;
        RamDetailsText.Text = FormatRamDetails();

        // GPU (preferir dedicada; con más de una, desplegable para elegir)
        var gpus = await gpuTask;
        _loggingService.LogInfo($"SistemaPage: GPUs obtenidas: {gpus.Count}");
        if (gpus.Count > 0)
        {
            // Preferir la GPU dedicada: primero la que tenga más VRAM dedicada (las
            // iGPU reportan 0 bytes), después la que no sea iGPU por nombre, y por
            // último la primera de la lista. Así un portátil con NVIDIA + iGPU AMD
            // muestra la NVIDIA, y un desktop con solo dGPU la muestra directo.
            var primaryGpu = gpus
                    .OrderByDescending(g => g.DedicatedMemoryBytes)
                    .FirstOrDefault(g => g.DedicatedMemoryBytes > 0)
                ?? gpus.FirstOrDefault(g => !g.Name.Contains("Radeon(TM)", StringComparison.OrdinalIgnoreCase) && !g.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                ?? gpus[0];

 // Orden para el desplegable: la dedicada primero, después el resto por
 // VRAM descendente (las iGPU, con 0 dedicada, quedan al final).
            var ordered = new List<GpuInfo> { primaryGpu };
            ordered.AddRange(gpus.Where(g => !ReferenceEquals(g, primaryGpu))
                                 .OrderByDescending(g => g.DedicatedMemoryBytes));
            _gpus = ordered;

            ConfigureGpuSelector(ordered.Count > 1);
            ShowGpuDetails(primaryGpu);

            if (ordered.Count > 1)
            {
 // Mostrar el chevron y marcar la GPU activa en el menú (el menú se llena
 // en ConfigureGpuSelector con la lista ordenada).
                GpuNameText.Text = primaryGpu.Name.Trim();
            }

        // La GPU que reportan las métricas en vivo: la elegida si hay selector
        // (coincide con la primaria al arrancar), null si solo hay una (la
 // lógica de primaria del servicio decide, como siempre).
            _systemInfoService.SelectedGpuName = ordered.Count > 1 ? primaryGpu.Name : null;
        }

        // Almacenamiento
        var disks = await diskTask;
        _loggingService.LogInfo($"SistemaPage: Discos obtenidos: {disks.Count}");
        long totalStorage = disks.Sum(d => d.TotalSizeBytes);
        _totalStorage = totalStorage;
        long totalFreeStorage = disks.Sum(d => d.FreeSpaceBytes);
        StorageTotalText.Text = FormatBytes(totalStorage);
        double storageUsage = totalStorage > 0 ? (double)(totalStorage - totalFreeStorage) / totalStorage * 100 : 0;
        StorageUsageText.Text = $"{storageUsage:F1}%";
        StorageUsageBar.Value = Math.Max(0, Math.Min(100, storageUsage));
        _storageFreeBytes = totalFreeStorage;
        StorageFreeText.Text = I18n.T("Libre: {0}", FormatBytes(totalFreeStorage));

        // Placa base
        var boardInfo = await boardTask;
        BoardManufacturerText.Text = boardInfo.Manufacturer;
        BoardProductText.Text = boardInfo.Product;

        // BIOS
        var biosInfo = await biosTask;
        BiosManufacturerText.Text = biosInfo.Manufacturer;
        BiosVersionText.Text = biosInfo.SMBIOSBIOSVersion;

        // Seguridad del firmware (TPM, Secure Boot, IOMMU)
        _securityFeatures = await securityTask;
        ApplySecurityFeatures();

        // Sistema Operativo
        var osInfo = await osTask;
        OsNameText.Text = osInfo.Name;
        OsDetailsText.Text = $"{osInfo.Version} / Build {osInfo.BuildNumber} · {osInfo.Architecture} · {osInfo.ComputerName}";

        // Todas las cards se revelan A LA VEZ, con una sola espera del mínimo del
        // skeleton: revelarlas de a una dejaba las que faltaban como bloques oscuros
        // al lado de las que ya mostraban datos.
        long elapsed = SkeletonWatch.ElapsedMilliseconds;
        if (elapsed < MinSkeletonVisibleMs)
            await Task.Delay((int)(MinSkeletonVisibleMs - elapsed));
        RevealAllCards();

        _loggingService.LogInfo("SistemaPage: datos cargados");

        // Traducir todo el contenido ahora que las cards están visibles
        I18n.ApplyToVisualTree(this);
    }

    // ===== Skeleton de carga por tarjeta =====
    private readonly List<Storyboard> _skeletonStoryboards = new();
    private readonly List<FrameworkElement> _skeletonPanels = new();

    private FrameworkElement?[] AllSkeletons => new FrameworkElement?[]
    {
        CpuSkeleton, GpuSkeleton, RamSkeleton, StorageSkeleton, OsSkeleton,
        BoardSkeleton, BiosSkeleton,
        TpmSkeleton, SecureBootSkeleton, IommuSkeleton, VbsSkeleton
    };

    private FrameworkElement?[] AllContents => new FrameworkElement?[]
    {
        CpuContent, GpuContent, RamContent, StorageContent, OsContent,
        BoardContent, BiosContent,
        TpmContent, SecureBootContent, IommuContent, VbsContent
    };

    /// <summary>
    /// Rellena las cards de seguridad del firmware (TPM / Secure Boot / IOMMU)
    /// con el estado detectado. Se usa al cargar y al cambiar de idioma: los
    /// estados son textos traducibles, así que se re-aplican con I18n.T.
    /// </summary>
    private void ApplySecurityFeatures()
    {
        try
        {
            // Botones de acción de las cards (TPM / VBS). El texto se asigna acá y no en el
            // XAML para que el cambio de idioma también los re-traduzca.
            TpmManageButtonText.Text = I18n.T("Administrar TPM");
            VbsOpenButtonText.Text = I18n.T("Abrir Seguridad de Windows");

            // TPM
            if (_securityFeatures.TpmPresent)
            {
                TpmStatusText.Text = I18n.T(_securityFeatures.TpmEnabled ? "Activo" : "Desactivado");
                TpmIndicator.Fill = StatusBrush(_securityFeatures.TpmEnabled ? "SuccessBrush" : "ErrorBrush");
                TpmVersionText.Text = string.IsNullOrEmpty(_securityFeatures.TpmSpecVersion)
                    ? ""
                    : I18n.T("Especificación {0}", _securityFeatures.TpmSpecVersion);
            }
            else
            {
                TpmStatusText.Text = I18n.T("No detectado");
                TpmIndicator.Fill = StatusBrush("WarningBrush");
                TpmVersionText.Text = "";
            }

            // Secure Boot: solo existe en firmware UEFI; en BIOS legacy no aplica.
            if (_securityFeatures.UefiFirmware)
            {
                SecureBootStatusText.Text = I18n.T(_securityFeatures.SecureBootEnabled ? "Activo" : "Desactivado");
                SecureBootIndicator.Fill = StatusBrush(_securityFeatures.SecureBootEnabled ? "SuccessBrush" : "ErrorBrush");
                SecureBootFirmwareText.Text = "UEFI";
            }
            else
            {
                SecureBootStatusText.Text = I18n.T("No disponible");
                SecureBootIndicator.Fill = StatusBrush("WarningBrush");
                SecureBootFirmwareText.Text = "BIOS";
            }

            // IOMMU: la tabla ACPI DMAR (Intel VT-d) / IVRS (AMD-Vi) prueba que el firmware
            // describe la unidad, NO que esté habilitada y traduciendo direcciones. Por eso
            // dice "Presente" y no "Activo": antes afirmaba más de lo que el dato permite.
            if (_securityFeatures.IommuPresent)
            {
                IommuStatusText.Text = I18n.T("Presente");
                IommuIndicator.Fill = StatusBrush("SuccessBrush");
                IommuVendorText.Text = _cpuVendor;
            }
            else
            {
                IommuStatusText.Text = I18n.T("No detectado");
                IommuIndicator.Fill = StatusBrush("WarningBrush");
                IommuVendorText.Text = "";
            }

            // VBS / HVCI: 0 desactivado, 1 configurado sin correr, 2 en ejecución,
            // -1 sin dato (WMI no disponible: NO se afirma que esté desactivado).
            switch (_securityFeatures.VbsStatus)
            {
                case 2:
                    VbsStatusText.Text = I18n.T("Activo");
                    VbsIndicator.Fill = StatusBrush("SuccessBrush");
                    break;
                case 1:
                    VbsStatusText.Text = I18n.T("Configurado");
                    VbsIndicator.Fill = StatusBrush("WarningBrush");
                    break;
                case 0:
                    VbsStatusText.Text = I18n.T("Desactivado");
                    VbsIndicator.Fill = StatusBrush("ErrorBrush");
                    break;
                default:
                    VbsStatusText.Text = I18n.T("No detectado");
                    VbsIndicator.Fill = StatusBrush("WarningBrush");
                    break;
            }
            // Detalle: HVCI (Memory Integrity) corre dentro de VBS/Core Isolation. Se informa
            // también el caso "configurado pero sin ejecutar" (VBS habilitado sin
            // hipervisor corriendo, o HVCI desactivado por un driver incompatible).
            // Una sola línea con el nombre técnico delante ("Memory Integrity / HVCI · Activa"),
            // para no agregar un renglón que estire la fila de cards. El texto largo
            // ("Integridad de memoria activa") se reserva para el aviso de Overclock USB.
            static string HvciText(string state) => $"{I18n.T("Memory Integrity / HVCI")} · {I18n.T(state)}";

            if (_securityFeatures.HvciRunning)
            {
                VbsDetailText.Text = HvciText("Activa");
                HvciIndicator.Fill = StatusBrush("SuccessBrush");
            }
            else if (_securityFeatures.HvciConfigured)
            {
                VbsDetailText.Text = HvciText("Configurada, sin ejecutar");
                HvciIndicator.Fill = StatusBrush("WarningBrush");
            }
            else if (_securityFeatures.VbsStatus >= 0)
            {
                VbsDetailText.Text = HvciText("Desactivada");
                HvciIndicator.Fill = StatusBrush("ErrorBrush");
            }
            else
            {
                VbsDetailText.Text = HvciText("No detectado");
                HvciIndicator.Fill = StatusBrush("WarningBrush");
            }
        }
        catch (Exception ex)
        {
            try { _loggingService.LogWarning($"Error aplicando estado de seguridad: {ex.Message}"); } catch { }
        }
    }

    /// <summary>
    /// Abre la consola del TPM (tpm.msc): activarlo, desactivarlo o borrarlo. Si Windows no
    /// lo tiene disponible, la propia consola avisa que hay que habilitarlo en la BIOS/UEFI.
    /// Es el método que documenta Microsoft para habilitar el TPM desde Windows.
    /// </summary>
    private void TpmManageButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("tpm.msc") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Sistema: no se pudo abrir la consola del TPM (tpm.msc): {ex.Message}");
        }
    }

    /// <summary>
    /// Abre Aislamiento del núcleo en Seguridad de Windows (deep link oficial), donde se
    /// activa o desactiva la Integridad de memoria (HVCI). Mismo destino que el aviso de
    /// Overclock USB, para que el usuario llegue siempre al mismo lugar.
    /// </summary>
    private void VbsOpenButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("windowsdefender://coreisolation") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Sistema: no se pudo abrir Seguridad de Windows: {ex.Message}");
        }
    }

    private void OnLanguageChanged()
    {
        // El tooltip se arma en código: se rehace con el idioma nuevo aunque la
        // página todavía no haya cargado los datos.
        UpdateCpuDriverBadge();

        if (_dataLoaded)
        {
            ApplySecurityFeatures();
            // Re-traducir los detalles compuestos que se armaron con el idioma anterior.
            RefreshLocalizedDetails();
        }
    }

    /// <summary>
    /// Muestra la badge de “falta driver” junto al uso del CPU cuando PawnIO no está
    /// instalado. Es la única forma de leer la temperatura del procesador, así que la
    /// badge ocupa ese lugar y lleva a Configuración → Drivers.
    /// </summary>
    private void UpdateCpuDriverBadge()
    {
        try
        {
            bool installed = _pawnIoService.GetStatus().Installed;
            CpuPawnIoMissingBadge.Visibility = installed ? Visibility.Collapsed : Visibility.Visible;
            ToolTipService.SetToolTip(CpuPawnIoMissingBadge, I18n.T("Abrir Configuración → Drivers"));
            _lastCpuDriverBadgeCheckUtc = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            _loggingService.LogDebug($"Sistema: no se pudo actualizar la badge de PawnIO: {ex.Message}");
        }
    }

    private void CpuPawnIoMissingBadge_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _navigationService.NavigateTo("configuracion", ConfiguracionPage.DriversTabParameter);
            // NavigateTo del servicio no mueve el highlight del navbar: sin esto la
            // barra seguía marcando Sistema mientras la página mostraba Configuración.
            App.MainWindowInstance?.HighlightNavigationPage("configuracion");
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"Sistema: no se pudo abrir Configuración → Drivers: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-arma los textos compuestos que dependen del idioma (núcleos/hilos, canal de
    /// RAM, "usados" y "Libre:"). El canal se guarda crudo y se traduce al vuelo, así
    /// que esto solo vuelve a formatear lo que ya se cargó.
    /// </summary>
    private void RefreshLocalizedDetails()
    {
        if (_cpuPhysicalCores > 0)
        {
            _cpuCoresText = I18n.T("{0} núcleos / {1} hilos", _cpuPhysicalCores, _cpuLogicalProcessors);
            CpuDetailsText.Text = _cpuFrequencyMhz > 0
                ? $"{FormatFrequency(_cpuFrequencyMhz)} · {_cpuCoresText}"
                : _cpuCoresText;
        }

        if (_ramChannelModeRaw.Length > 0)
            RamDetailsText.Text = FormatRamDetails();

        if (_ramUsedBytes > 0)
            RamUsedText.Text = I18n.T("· {0} usados", FormatBytes(_ramUsedBytes));

        if (_storageFreeBytes > 0)
            StorageFreeText.Text = I18n.T("Libre: {0}", FormatBytes(_storageFreeBytes));
    }

    /// <summary>
    /// Texto de detalles de la card de RAM: modo de canal traducido al vuelo (Core
    /// entrega "Dual Channel" crudo, la traducción vive en la UI) + velocidad si la hay.
    /// </summary>
    private string FormatRamDetails()
    {
        var mode = TranslateChannelMode(_ramChannelModeRaw);
        return _ramSpeedMHz > 0 ? $"{mode} · {_ramSpeedMHz} MHz" : mode;
    }

    /// <summary>Traduce el modo de canal crudo ("Dual Channel", "Single Channel"…)
    /// al idioma activo; si es un valor desconocido, lo devuelve tal cual.</summary>
    private static string TranslateChannelMode(string raw) => raw switch
    {
        "Single Channel" => I18n.T("Canal simple"),
        "Dual Channel" => I18n.T("Canal doble"),
        "Triple Channel" => I18n.T("Canal triple"),
        "Quad Channel" => I18n.T("Canal cuádruple"),
        _ => raw
    };

    private static SolidColorBrush StatusBrush(string key) => ThemeBrushes.Get(key);

    /// <summary>
    /// Anima el COLOR de los bloques de cada skeleton con un pulso hasta que las cards se
    /// revelan.
    ///
    /// POR QUÉ NO SE ANIMA LA OPACIDAD: animar la opacidad dentro de una card la promueve a la
    /// capa de composición, y el vidrio del tema (el <c>backdrop</c> desenfocado que pinta
    /// <see cref="GlassBlurBrush"/>) puede quedar sin resolver mientras la animación existe. En
    /// las capturas, las cards con el pulso encima se veían casi negras (#16191C) frente a su
    /// gris de vidrio (#353738). Animar el color de un pincel PROPIO de cada card repinta los
    /// bloques sin tocar la opacidad de nada, así que el vidrio no se pierde.
    ///
    /// Los bloques de una card comparten un pincel propio (no el del tema, que usan todas):
    /// una sola animación por card y ningún riesgo de pintar de más en el resto de la UI.
    /// </summary>
    private void StartSkeletonPulse()
    {
        try
        {
            _skeletonPanels.Clear();
            foreach (var el in AllSkeletons)
                if (el is FrameworkElement fe) _skeletonPanels.Add(fe);

            if (_skeletonPanels.Count == 0) return;

            // UN solo Storyboard para TODOS los paneles: cada Begin() trae su
            // propio reloj, y antes se lanzaba una animación por bloque, así que
            // los últimos arrancaban decenas de milisegundos atrasados. Por eso
            // unas cards quedaban en el pico del pulso y otras en el valle: se
            // veían más oscuras. Con un storyboard único comparten reloj y todas
            // respiran al mismo tiempo.
            var sb = new Storyboard
            {
                RepeatBehavior = RepeatBehavior.Forever,
                AutoReverse = true
            };

            foreach (var fe in _skeletonPanels)
            {
                if (SkeletonBrush(fe) is not { } brush) continue;

                var anim = new ColorAnimation
                {
                    From = brush.Color,
                    To = Brighter(brush.Color),
                    Duration = new Duration(TimeSpan.FromMilliseconds(900)),
                    // El color de un pincel no es una propiedad "independiente": se anima
                    // en el hilo de UI. Son 11 animaciones chicas, no un efecto por frame.
                    EnableDependentAnimation = true
                };
                Storyboard.SetTarget(anim, brush);
                Storyboard.SetTargetProperty(anim, "Color");
                sb.Children.Add(anim);
            }

            _skeletonStoryboards.Add(sb);
            sb.Begin();
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"No se pudo iniciar la animación de carga: {ex.Message}");
        }
    }

    /// <summary>
    /// Pincel propio del pulso para un skeleton: copia el color de sus bloques en una
    /// instancia nueva (compartida solo por los bloques de ESA card) y se la asigna. Así la
    /// animación de color no toca el pincel del tema, que comparten todas las superficies.
    /// </summary>
    private static SolidColorBrush? SkeletonBrush(FrameworkElement panel)
    {
        var blocks = Descendants(panel).OfType<Rectangle>().ToList();
        if (blocks.Count == 0) return null;

        var baseColor = (blocks[0].Fill as SolidColorBrush)?.Color
                        ?? Windows.UI.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF);
        var brush = new SolidColorBrush(baseColor);
        foreach (var block in blocks)
            block.Fill = brush;
        return brush;
    }

    /// <summary>Variante más luminosa del color del pulso (sube el alfa, no el RGB).</summary>
    private static Windows.UI.Color Brighter(Windows.UI.Color color)
        => Windows.UI.Color.FromArgb((byte)Math.Min(255, color.A + 0x1E), color.R, color.G, color.B);

    /// <summary>Recorre el subárbol de un panel sin depender del árbol visual (los hijos de un
    /// StackPanel ya existen cuando corre la animación).</summary>
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        if (root is not Panel panel) yield break;
        foreach (var child in panel.Children)
        {
            yield return child;
            foreach (var nested in Descendants(child))
                yield return nested;
        }
    }

    /// <summary>Detiene el pulso de los skeletons.</summary>
    private void StopSkeletonPulse()
    {
        foreach (var sb in _skeletonStoryboards)
        {
            try { sb.Stop(); } catch { }
        }
        _skeletonStoryboards.Clear();
        _skeletonPanels.Clear();
    }

    private void HideSkeleton(FrameworkElement? skeleton)
    {
        if (skeleton == null) return;
        skeleton.Visibility = Visibility.Collapsed;

        // Si ya no queda ningún skeleton visible, detener las animaciones de pulso
        if (AllSkeletons.All(s => s == null || s.Visibility != Visibility.Visible))
            StopSkeletonPulse();
    }

    /// <summary>
    /// Revela TODAS las cards de una vez: oculta los skeletons y muestra el contenido
    /// real, que arranca Collapsed (así el skeleton nunca deja ver el HUD atrás, sin
    /// depender del z-order ni de la opacidad del fondo). Se usa al terminar la carga y
    /// también en el camino de error, donde el contenido queda con los valores "--".
    /// </summary>
    private void RevealAllCards()
    {
        foreach (var el in AllSkeletons)
            HideSkeleton(el);
        foreach (var c in AllContents)
        {
            if (c != null)
                c.Visibility = Visibility.Visible;
        }
        StopSkeletonPulse();

        // El contenido mide menos que el skeleton, así que al revelarse las cards se
        // achican y todo lo de abajo sube. Los parches de desenfoque quedaban medidos con
        // la geometría vieja: las cards de arriba se veían sin su vidrio (más oscuras que
        // las de abajo, que todavía caían sobre un parche) hasta el próximo pase, que solo
        // llegaba al scrollear. Se pide el rearmado un tick después, con el layout ya
        // aplicado, para que el vidrio quede en su lugar sin que el usuario toque nada.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => PanelBlurLayer.ContentChanged("Sistema: cards reveladas"));
    }

    private void StartMonitoring()
    {
        if (_monitoringActive) return;
        // Con la ventana en la bandeja no se monitorea. OnLoaded es async (lecturas
        // WMI) y puede terminar DESPUÉS del HideWindow del arranque minimizado:
        // reencendía el tick de 1 s en segundo plano, y ese gasto fijo (0,3-0,6 % de
        // CPU) solo se iba al abrir y cerrar la ventana una vez.
        if (_pausedByTray) return;
        _monitoringActive = true;

        _systemInfoService.OnMetricsUpdated += OnMetricsUpdatedHandler;
        _systemInfoService.StartMonitoring(1000);
        _loggingService.LogInfo("SistemaPage: monitoreo iniciado");
    }

    private void StopMonitoring()
    {
        if (!_monitoringActive) return;
        _monitoringActive = false;

        _systemInfoService.OnMetricsUpdated -= OnMetricsUpdatedHandler;
        _systemInfoService.StopMonitoring();
        _loggingService.LogInfo("SistemaPage: monitoreo detenido");
    }

    /// <summary>
    /// Pausa de bandeja (IBackgroundPausable): Stop real del monitoreo — el tick
    /// de 1 s (WMI/LHM) no debe seguir con la ventana oculta.
    /// </summary>
    public void PauseBackgroundTimers()
    {
        _pausedByTray = true;
        StopMonitoring();
    }

    /// <summary>
    /// Reanudación desde bandeja (IBackgroundPausable): solo si la página está
    /// activa (es la visible) y la ventana volvió a mostrarse.
    /// </summary>
    public void ResumeBackgroundTimers()
    {
        _pausedByTray = false;
        if (_isActive && _dataLoaded && App.MainWindowInstance?.IsWindowVisible == true)
            StartMonitoring();
    }

    private void OnMetricsUpdatedHandler(SystemMetrics metrics)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // CPU: uso + frecuencia real + temperatura
            CpuUsageText.Text = $"{metrics.CpuUsagePercent:F1}%";
            CpuUsageBar.Value = Math.Max(0, Math.Min(100, metrics.CpuUsagePercent));
            CpuDetailsText.Text = $"{FormatFrequency(metrics.CpuFrequencyMHz)} · {_cpuCoresText}";
            CpuTempText.Text = metrics.CpuTemperatureCelsius > 0
                ? $"· {metrics.CpuTemperatureCelsius:F0}°C"
                : "";

            // El driver puede instalarse o quitarse desde Configuración mientras la
            // página sigue abierta. No hace falta consultar el registro cada segundo:
            // con 5 s la badge reacciona sin sumar trabajo al tick de métricas.
            if ((DateTime.UtcNow - _lastCpuDriverBadgeCheckUtc).TotalSeconds >= 5)
                UpdateCpuDriverBadge();

            // RAM: uso + usados (al lado del %) — el canal y MHz son estáticos, ya cargados
            RamUsageText.Text = $"{metrics.MemoryUsagePercent:F1}%";
            RamUsageBar.Value = Math.Max(0, Math.Min(100, metrics.MemoryUsagePercent));
            // Clave "· {0} usados" (la misma que usan los otros dos tramos de la página):
            // acá estaba el literal armado a mano, así que el "usados" volvía en español
            // cada segundo, en cualquier idioma.
            RamUsedText.Text = I18n.T("· {0} usados", FormatBytes(metrics.MemoryUsedBytes));

            // GPU: uso + temperatura (como el Administrador de tareas)
            if (metrics.Gpu != null)
            {
                GpuUsageText.Text = $"{metrics.Gpu.UsagePercent:F1}%";
                GpuUsageBar.Value = Math.Max(0, Math.Min(100, metrics.Gpu.UsagePercent));
                GpuTempText.Text = metrics.Gpu.TemperatureCelsius > 0
                    ? $"· {metrics.Gpu.TemperatureCelsius:F0}°C"
                    : "";
            }

            // Almacenamiento: uso agregado (se refresca cada ~10s con la caché de discos)
            if (metrics.Disks.Count > 0)
            {
                double storageUsage = metrics.Disks.Average(d => d.UsagePercent);
                StorageUsageText.Text = $"{storageUsage:F1}%";
                StorageUsageBar.Value = Math.Max(0, Math.Min(100, storageUsage));
                if (_totalStorage > 0)
                    _storageFreeBytes = (long)(_totalStorage * (1 - storageUsage / 100.0));
        StorageFreeText.Text = I18n.T("Libre: {0}", FormatBytes(_storageFreeBytes));
            }
        });
    }

    private void SetCpuLogo(string cpuName)
    {
        try
        {
            var upper = cpuName.ToUpperInvariant();
            string logoPath;
            if (upper.Contains("AMD"))
                logoPath = "ms-appx:///logos/AmdLogo.png";
            else if (upper.Contains("INTEL"))
                logoPath = "ms-appx:///logos/IntelLogo.png";
            else
                return;

            CpuLogoImage.Source = new BitmapImage(new Uri(logoPath));
        }
        catch { }
    }

    private void SetGpuLogo(string gpuName)
    {
        try
        {
            var upper = gpuName.ToUpperInvariant();
            string logoPath;
            if (upper.Contains("NVIDIA"))
                logoPath = "ms-appx:///logos/NvidiaLogo.png";
            else if (upper.Contains("AMD") || upper.Contains("RADEON"))
                logoPath = "ms-appx:///logos/AmdLogo.png";
            else
                return;

            GpuLogoImage.Source = new BitmapImage(new Uri(logoPath));
        }
        catch { }
    }

 /// <summary>
 /// Con más de una GPU aparece la flechita (chevron) junto al nombre: el nombre
 /// sigue siendo el mismo TextBlock de siempre y al hacer clic en el conjunto
 /// abre un MenuFlyout para elegir qué GPU reporta las métricas de la card.
 /// Los ítems son MenuFlyoutItem (NO ToggleMenuFlyoutItem): el toggle reserva
 /// columna fija de check a la izquierda y metía sangría en el desplegable.
 /// Acá el check va a la derecha (Icon="✓") con el texto pegado a la izquierda.
 /// </summary>
    private void ConfigureGpuSelector(bool multiGpu)
    {
        GpuChevron.Visibility = multiGpu ? Visibility.Visible : Visibility.Collapsed;
        if (multiGpu)
        {
            if (GpuNameSelector.ContextFlyout is MenuFlyout menu)
            {
                menu.Items.Clear();
                var current = GpuNameText.Text;
                if (_gpus != null)
                {
                    foreach (var g in _gpus)
                    {
                        var name = g.Name.Trim();
                        var item = new MenuFlyoutItem
                        {
                            Text = name,
                            Icon = string.Equals(name, current, StringComparison.Ordinal) ? new FontIcon { Glyph = "\uE73E", FontSize = 12 } : null,
                            Tag = string.Equals(name, current, StringComparison.Ordinal)
                        };
                        item.Click += (_, _) =>
                        {
                            GpuNameText.Text = name;
 // Re-marcar el check dentro del mismo menú (check a la derecha).
                            foreach (var it in menu.Items.OfType<MenuFlyoutItem>())
                            {
                                var active = string.Equals(it.Text, name, StringComparison.Ordinal);
                                it.Icon = active ? new FontIcon { Glyph = "\uE73E", FontSize = 12 } : null;
                                it.Tag = active;
                            }
 // Misma lógica que tenía el SelectionChanged del ComboBox.
                            var gpu = _gpus?.FirstOrDefault(g => string.Equals(g.Name.Trim(), name, StringComparison.Ordinal));
                            if (gpu != null) ShowGpuDetails(gpu);
                            _systemInfoService.SelectedGpuName = name;
                            _loggingService.LogInfo($"SistemaPage: GPU seleccionada: {name}");
                        };
                        menu.Items.Add(item);
                    }
                }
            }
            if (ToolTipService.GetToolTip(GpuNameSelector) == null)
                ToolTipService.SetToolTip(GpuNameSelector, I18n.T("Elegí qué GPU mostrar"));
        }
    }

 /// <summary>
 /// Abre el menú de selección de GPU al hacer clic en el nombre (texto + chevron).
 /// El MenuFlyout ya vive en el ContextFlyout del StackPanel; FocusedIndex lo
 /// posiciona bajo el elemento.
 /// </summary>
    private void GpuNameSelector_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (GpuChevron.Visibility != Visibility.Visible) return; // mono-GPU: nada que elegir
        if (GpuNameSelector.ContextFlyout is MenuFlyout menu)
        {
            menu.ShowAt(GpuNameSelector, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom });
        }
    }

 /// <summary>Refresca los datos estáticos de la card (logo, VRAM) y resetea las métricas en vivo.</summary>
    private void ShowGpuDetails(GpuInfo gpu)
    {
        GpuNameText.Text = gpu.Name.Trim();
        SetGpuLogo(gpu.Name);
        GpuUsageText.Text = "0%";
        GpuUsageBar.Value = 0;
        GpuTempText.Text = "";
        // iGPU: poca memoria dedicada (recorte del BIOS) pero usa la RAM del
        // sistema como VRAM — mostrarla porque es la cifra que importa.
        // El separador es el mismo puntito "·" de las demás cards (CPU, RAM).
        if (gpu.DedicatedMemoryBytes > 0 && gpu.SharedMemoryBytes > 0 && gpu.DedicatedMemoryBytes < 2L * 1024 * 1024 * 1024)
            // "compartida" no existe como clave de traducción y era un adjetivo en
            // español pegado al lado de un número en cualquier idioma: (RAM) dice lo
            // mismo (para una iGPU la memoria compartida ES la RAM) y se lee igual en
            // todos los idiomas, sin inventar una clave nueva.
            GpuVramText.Text = $"VRAM: {FormatVram(gpu.DedicatedMemoryBytes)} · {FormatVram(gpu.SharedMemoryBytes)} (RAM)";
        else
            GpuVramText.Text = gpu.DedicatedMemoryBytes > 0
                ? $"VRAM: {FormatVram(gpu.DedicatedMemoryBytes)}"
                : "";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024 * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private static string FormatVram(long bytes)
    {
        var gb = bytes / 1073741824.0;
        if (gb >= 1) return $"{gb:F1} GB";
        return $"{bytes / 1048576.0:F0} MB";
    }

    private static string FormatFrequency(double mhz)
    {
        if (mhz <= 0) return "--";
        if (mhz >= 1000) return $"{mhz / 1000.0:F2} GHz";
        return $"{mhz:F0} MHz";
    }

}
