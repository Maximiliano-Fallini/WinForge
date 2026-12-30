using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;

namespace WinForge.Component.Limpieza;

/// <summary>
/// Construcción de la UI de Limpieza del dispositivo. El layout vive en
/// LimpiezaLayout.txt (XAML de runtime: sin x:Class ni handlers) y los controles
/// con nombre se enlazan a los campos que usa la lógica de la página.
/// </summary>
public sealed partial class LimpiezaPage : Page
{
    private readonly IServiceProvider _services;

    private Border LimpiezaNavBar = null!;
    private SelectorBar LimpiezaTabs = null!;
    private Grid LimpiezaTab = null!;
    private Border ChequeoHeroCard = null!;
    private StackPanel ChequeoPhaseDots = null!;
    private TextBlock ChequeoPhaseTitle = null!;
    private TextBlock ChequeoTotalsText = null!;
    private TextBlock ChequeoToCleanText = null!;
    private TextBlock ChequeoFeedbackText = null!;
    private StackPanel ChequeoHeroDetails = null!;
    private Button ChequeoPhaseActionButton = null!;
    private Button ChequeoSkipPhaseButton = null!;
    private ScrollViewer LimpiezaScroll = null!;
    private Grid ChequeoContentRoot = null!;
    private StackPanel ChequeoStartPanel = null!;
    private StackPanel CustomGroupChecksHost = null!;
    private TextBlock CustomStartFeedback = null!;
    private Button ChequeoAnalyzeButton = null!;
    private StackPanel ChequeoProgressPanel = null!;
    private SpeedometerGauge ChequeoRing = null!;
    private TextBlock ChequeoProgressText = null!;
    private Button ChequeoCancelButton = null!;
    private StackPanel ChequeoResultsPanel = null!;
    private StackPanel ChequeoPhase1View = null!;
    private StackPanel ChequeoBrowserSection = null!;
    private TextBlock ChequeoBrowserTotal = null!;
    private StackPanel ChequeoBrowsersHost = null!;
    private StackPanel CategoriesHost = null!;
    private StackPanel ChequeoPhase2View = null!;
    private StackPanel ChequeoAppsSection = null!;
    private TextBlock ChequeoAppsTotal = null!;
    private StackPanel ChequeoAppsHost = null!;
    private StackPanel ChequeoPhase3View = null!;
    private StackPanel ChequeoStartupSection = null!;
    private TextBlock ChequeoStartupTotal = null!;
    private StackPanel ChequeoStartupHost = null!;
    private ScrollViewer DupTab = null!;
    private ComboBox DupDrivePicker = null!;
    private TextBox DupPathBox = null!;
    private Button DupScanButton = null!;
    private CheckBox DupRecycleToggle = null!;
    private StackPanel DupProgressPanel = null!;
    private SpeedometerGauge DupRing = null!;
    private TextBlock DupProgressText = null!;
    private Button DupCancelButton = null!;
    private Border DupResultsCard = null!;
    private TextBlock DupSummaryText = null!;
    private TextBlock DupDetailText = null!;
    private Button DupDeleteButton = null!;
    private StackPanel DupGroupsHost = null!;
    private Button DupShowMoreButton = null!;
    private TextBlock DupFeedbackText = null!;

    private void BuildUi()
    {
        var xaml = LoadLayout();
        var root = (FrameworkElement)XamlReader.Load(xaml);
        Content = root;

        var found = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);
        CollectNamed(root, found);

        Border B(string name) => (Border)found[name];
        TextBlock Tb(string name) => (TextBlock)found[name];
        StackPanel Sp(string name) => (StackPanel)found[name];
        Button Bt(string name) => (Button)found[name];

        LimpiezaNavBar = B(nameof(LimpiezaNavBar));
        LimpiezaTabs = (SelectorBar)found[nameof(LimpiezaTabs)];
        LimpiezaTab = (Grid)found[nameof(LimpiezaTab)];
        ChequeoHeroCard = B(nameof(ChequeoHeroCard));
        ChequeoPhaseDots = Sp(nameof(ChequeoPhaseDots));
        ChequeoPhaseTitle = Tb(nameof(ChequeoPhaseTitle));
        ChequeoTotalsText = Tb(nameof(ChequeoTotalsText));
        ChequeoToCleanText = Tb(nameof(ChequeoToCleanText));
        ChequeoFeedbackText = Tb(nameof(ChequeoFeedbackText));
        ChequeoHeroDetails = Sp(nameof(ChequeoHeroDetails));
        ChequeoPhaseActionButton = Bt(nameof(ChequeoPhaseActionButton));
        ChequeoSkipPhaseButton = Bt(nameof(ChequeoSkipPhaseButton));
        LimpiezaScroll = (ScrollViewer)found[nameof(LimpiezaScroll)];
        ChequeoContentRoot = (Grid)found[nameof(ChequeoContentRoot)];
        ChequeoStartPanel = Sp(nameof(ChequeoStartPanel));
        CustomGroupChecksHost = Sp(nameof(CustomGroupChecksHost));
        CustomStartFeedback = Tb(nameof(CustomStartFeedback));
        ChequeoAnalyzeButton = Bt(nameof(ChequeoAnalyzeButton));
        ChequeoProgressPanel = Sp(nameof(ChequeoProgressPanel));
        ChequeoRing = ReplaceGauge(found[nameof(ChequeoRing)]);
        ChequeoProgressText = Tb(nameof(ChequeoProgressText));
        ChequeoCancelButton = Bt(nameof(ChequeoCancelButton));
        ChequeoResultsPanel = Sp(nameof(ChequeoResultsPanel));
        ChequeoPhase1View = Sp(nameof(ChequeoPhase1View));
        ChequeoBrowserSection = Sp(nameof(ChequeoBrowserSection));
        ChequeoBrowserTotal = Tb(nameof(ChequeoBrowserTotal));
        ChequeoBrowsersHost = Sp(nameof(ChequeoBrowsersHost));
        CategoriesHost = Sp(nameof(CategoriesHost));
        ChequeoPhase2View = Sp(nameof(ChequeoPhase2View));
        ChequeoAppsSection = Sp(nameof(ChequeoAppsSection));
        ChequeoAppsTotal = Tb(nameof(ChequeoAppsTotal));
        ChequeoAppsHost = Sp(nameof(ChequeoAppsHost));
        ChequeoPhase3View = Sp(nameof(ChequeoPhase3View));
        ChequeoStartupSection = Sp(nameof(ChequeoStartupSection));
        ChequeoStartupTotal = Tb(nameof(ChequeoStartupTotal));
        ChequeoStartupHost = Sp(nameof(ChequeoStartupHost));
        DupTab = (ScrollViewer)found[nameof(DupTab)];
        DupDrivePicker = (ComboBox)found[nameof(DupDrivePicker)];
        DupPathBox = (TextBox)found[nameof(DupPathBox)];
        DupScanButton = Bt(nameof(DupScanButton));
        DupRecycleToggle = (CheckBox)found[nameof(DupRecycleToggle)];
        DupProgressPanel = Sp(nameof(DupProgressPanel));
        DupRing = ReplaceGauge(found[nameof(DupRing)]);
        DupProgressText = Tb(nameof(DupProgressText));
        DupCancelButton = Bt(nameof(DupCancelButton));
        DupResultsCard = B(nameof(DupResultsCard));
        DupSummaryText = Tb(nameof(DupSummaryText));
        DupDetailText = Tb(nameof(DupDetailText));
        DupDeleteButton = Bt(nameof(DupDeleteButton));
        DupGroupsHost = Sp(nameof(DupGroupsHost));
        DupShowMoreButton = Bt(nameof(DupShowMoreButton));
        DupFeedbackText = Tb(nameof(DupFeedbackText));

        // Eventos que en el XAML compilado iban como atributos (XamlReader no los admite).
        LimpiezaTabs.SelectionChanged += LimpiezaTabs_SelectionChanged;
        ChequeoAnalyzeButton.Click += ChequeoAnalyzeButton_Click;
        ChequeoCancelButton.Click += ChequeoCancelButton_Click;
        ChequeoPhaseActionButton.Click += ChequeoPhaseActionButton_Click;
        ChequeoSkipPhaseButton.Click += ChequeoSkipPhaseButton_Click;
        DupDrivePicker.SelectionChanged += DupDrivePicker_SelectionChanged;
        DupScanButton.Click += DupScanButton_Click;
        DupCancelButton.Click += DupCancelButton_Click;
        DupDeleteButton.Click += DupDeleteButton_Click;
        DupShowMoreButton.Click += DupShowMoreButton_Click;
    }

    private static string LoadLayout()
    {
        var assembly = typeof(LimpiezaPage).Assembly;
        using var stream = assembly.GetManifestResourceStream("WinForge.Component.Limpieza.LimpiezaLayout.txt")
            ?? throw new InvalidOperationException("No se encontró el layout de Limpieza.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static void CollectNamed(DependencyObject node, Dictionary<string, FrameworkElement> found)
    {
        if (node is FrameworkElement fe && !string.IsNullOrEmpty(fe.Name))
            found[fe.Name] = fe;

        switch (node)
        {
            case Panel panel:
                foreach (var child in panel.Children)
                    CollectNamed(child, found);
                break;
            case Border border when border.Child is not null:
                CollectNamed(border.Child, found);
                break;
            case ContentControl content when content.Content is DependencyObject contentChild:
                CollectNamed(contentChild, found);
                break;
            case ScrollViewer scroll when scroll.Content is DependencyObject scrollChild:
                CollectNamed(scrollChild, found);
                break;
            case SelectorBar selector:
                foreach (var item in selector.Items)
                    if (item is DependencyObject itemNode) CollectNamed(itemNode, found);
                break;
        }
    }

    private static SpeedometerGauge ReplaceGauge(FrameworkElement placeholder)
    {
        var gauge = new SpeedometerGauge
        {
            HorizontalAlignment = placeholder.HorizontalAlignment,
            VerticalAlignment = placeholder.VerticalAlignment,
            Margin = placeholder.Margin
        };
        if (placeholder.Parent is Panel panel)
        {
            int index = panel.Children.IndexOf(placeholder);
            if (index >= 0)
            {
                panel.Children.RemoveAt(index);
                panel.Children.Insert(index, gauge);
            }
        }
        return gauge;
    }
}
