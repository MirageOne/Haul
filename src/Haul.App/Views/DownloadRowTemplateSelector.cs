using Haul.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Haul.Views;

/// <summary>Package headers and downloads share one list but look different.</summary>
public sealed partial class DownloadRowTemplateSelector : DataTemplateSelector
{
    public DataTemplate? PackageTemplate { get; set; }

    public DataTemplate? DownloadTemplate { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) =>
        item is PackageViewModel ? PackageTemplate : DownloadTemplate;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}
