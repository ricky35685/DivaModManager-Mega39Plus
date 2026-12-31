using System.Windows;
using System.Windows.Controls;
using DivaModManager.UI;
using Xunit;

namespace DivaModManager.WpfTests;

public sealed partial class WorkspaceFlow
{
    private static void CheckThemeLayout(MainWindow window)
    {
        window.UpdateLayout();
        var art = Assert.IsType<Control>(window.Navigation.Template.FindName("HeaderArt", window.Navigation));
        Assert.False(art.IsHitTestVisible);
        Assert.False(art.Focusable);
        Assert.False(art.IsTabStop);
        var solo = Assert.IsType<Control>(art.Template.FindName("Solo", art));
        var family = Assert.IsType<Viewbox>(art.Template.FindName("Panorama", art));
        Assert.Equal(MikuArtwork.Banner != null, family.IsVisible);
        Assert.Equal(MikuArtwork.Banner == null && MikuArtwork.Portrait != null, solo.IsVisible);
        Assert.True(art.ActualWidth > 0);
        Assert.InRange(art.ActualHeight, MikuArtwork.HeaderHeight - 2, MikuArtwork.HeaderHeight + 1);

        // The overlay above the tab strip must leave tabs and toolbar controls clickable.
        var items = new FrameworkElement[] { window.Brand, window.ModManager, window.GBModBrowser,
            window.DMAModBrowser, art, window.GameTools };
        var right = 0d;
        foreach (var item in items)
        {
            var left = item.TranslatePoint(new Point(), window).X;
            Assert.True(left >= right - 1, $"{item.Name} overlaps the previous header item.");
            right = left + item.ActualWidth;
        }
        Assert.True(right <= window.ActualWidth);
        Assert.Equal(MikuArtwork.Banner == null && MikuArtwork.Portrait == null ? 62 : 88, MikuArtwork.HeaderHeight);
    }
}
