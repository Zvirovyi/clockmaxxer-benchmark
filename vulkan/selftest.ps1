# Checks the shared Vulkan engine. -Validate uses the Khronos validation layer (Steam's copy by default).
param([switch]$Validate, [string]$LayerDir = 'C:\Program Files (x86)\Steam\bin\cef\cef.win64', [switch]$NoWindow)
Add-Type -Path "$PSScriptRoot\VkCore.cs", "$PSScriptRoot\VkWindow.cs", "$PSScriptRoot\VkSelfTest.cs" -ReferencedAssemblies System.Core -IgnoreWarnings
exit [Clockmaxxer.VkSelfTest]::Run("$PSScriptRoot\shaders\bin", $(if ($Validate) { $LayerDir } else { $null }), -not $NoWindow)
