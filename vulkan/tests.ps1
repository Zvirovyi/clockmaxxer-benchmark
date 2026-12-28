# Vulkan tests known to host.ps1. Files are in tests\. Window: none, small or full. Method defaults to Test.
@{
    peakclock  = @{ Files = @('VkPeakClock.cs'); Class = 'VkPeakClock'; Window = 'none' }
    clockmax   = @{ Files = @('VkClockMax.cs'); Class = 'VkClockMax'; Window = 'none' }
    clockhunt  = @{ Files = @('VkClockHunt.cs'); Class = 'VkClockHunt'; Window = 'small' }
    coldpeak   = @{ Files = @('VkClockHunt.cs'); Class = 'VkClockHunt'; Method = 'ColdPeak'; Window = 'none' }
    dutyhunt   = @{ Files = @('VkDutyHunt.cs'); Class = 'VkDutyHunt'; Window = 'none' }
    quick      = @{ Files = @('VkQuickGame.cs'); Class = 'VkQuickGame'; Method = 'Quick'; Window = 'full' }
    game       = @{ Files = @('VkQuickGame.cs'); Class = 'VkQuickGame'; Method = 'Game'; Window = 'full' }
    ue         = @{ Files = @('VkUe.cs'); Class = 'VkUe'; Method = 'Ue'; Window = 'full' }
    edge       = @{ Files = @('VkUe.cs'); Class = 'VkUe'; Method = 'Edge'; Window = 'full' }
    peak       = @{ Files = @('VkUe.cs'); Class = 'VkUe'; Method = 'Peak'; Window = 'full' }
    siege      = @{ Files = @('VkSiege.cs'); Class = 'VkSiege'; Method = 'Siege'; Window = 'full' }
    siegeclock = @{ Files = @('VkSiege.cs'); Class = 'VkSiege'; Method = 'SiegeClock'; Window = 'full' }
    raster     = @{ Files = @('VkRaster.cs'); Class = 'VkRaster'; Window = 'small' }
    vram       = @{ Files = @('VkVram.cs'); Class = 'VkVram'; Window = 'none' }
    framegen   = @{ Files = @('VkFrameGen.cs'); Class = 'VkFrameGen'; Window = 'full' }
}
