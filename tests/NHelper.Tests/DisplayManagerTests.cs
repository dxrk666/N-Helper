using System;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class DisplayManagerTests
{
    [Fact]
    public void SelectAutoRefreshRate_BatteryPicks60OrNearestLowerOrLowest()
    {
        // DC: prefers exact 60 Hz when available
        Assert.Equal(60, DisplayManager.SelectAutoRefreshRate(new[] { 60, 165 }, isAcPower: false, chosenAcHz: 165));
        Assert.Equal(60, DisplayManager.SelectAutoRefreshRate(new[] { 48, 60, 144 }, isAcPower: false, chosenAcHz: 144));

        // DC: when 60 Hz is absent, picks the highest supported rate <= 60 Hz
        Assert.Equal(48, DisplayManager.SelectAutoRefreshRate(new[] { 48, 120 }, isAcPower: false, chosenAcHz: 120));
        Assert.Equal(50, DisplayManager.SelectAutoRefreshRate(new[] { 48, 50, 120 }, isAcPower: false, chosenAcHz: 120));

        // DC: when all supported rates are > 60 Hz, picks the lowest supported rate (never hardcoded 60)
        Assert.Equal(72, DisplayManager.SelectAutoRefreshRate(new[] { 72, 144 }, isAcPower: false, chosenAcHz: 144));
        Assert.Equal(72, DisplayManager.SelectAutoRefreshRate(new[] { 144, 72 }, isAcPower: false, chosenAcHz: 144));

        // DC: empty list falls back to 60 Hz as last resort
        Assert.Equal(60, DisplayManager.SelectAutoRefreshRate(Array.Empty<int>(), isAcPower: false, chosenAcHz: 165));

        // AC: honors chosenAcHz when positive, otherwise picks the maximum supported rate (or 0 if empty)
        Assert.Equal(120, DisplayManager.SelectAutoRefreshRate(new[] { 60, 120, 165 }, isAcPower: true, chosenAcHz: 120));
        Assert.Equal(165, DisplayManager.SelectAutoRefreshRate(new[] { 60, 120, 165 }, isAcPower: true, chosenAcHz: 0));
        Assert.Equal(144, DisplayManager.SelectAutoRefreshRate(new[] { 144, 72 }, isAcPower: true, chosenAcHz: 0));
        Assert.Equal(0, DisplayManager.SelectAutoRefreshRate(Array.Empty<int>(), isAcPower: true, chosenAcHz: 0));
    }
}
