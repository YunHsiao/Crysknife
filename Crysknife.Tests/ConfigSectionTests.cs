namespace Crysknife.Tests;

public class ConfigSectionTests
{
    [Fact]
    public void DirectoryRemap_PreservesTargetHierarchy()
    {
        Dictionary<string, string> settings = new()
        {
            ["RemapTarget"] = "Redirected",
            ["RemapIf"] = "Always",
        };
        ConfigSection section = new(settings, "Runtime");
        string target = Path.Combine("Runtime", "GfxDevice", "GpuProgram.cpp");

        RemapResult result = section.Remap(target, out string remapped, ".patch");

        Assert.Equal(RemapResult.Remapped, result);
        Assert.Equal(Path.Combine("Redirected", target + ".patch"), remapped);
    }

    [Fact]
    public void FileRemap_ReplacesExactFileAndPreservesPatchSuffix()
    {
        string originalTarget = Path.Combine("Runtime", "GfxDevice", "GpuProgram.cpp");
        string fileTarget = Path.Combine("Runtime", "GfxDevice", "GpuProgramParameters.cpp");
        Dictionary<string, string> settings = new()
        {
            ["RemapTarget"] = fileTarget,
            ["RemapIf"] = "Always",
        };
        ConfigSection section = new(settings, originalTarget);

        RemapResult result = section.Remap(originalTarget, out string remapped, ".protected.patch");

        Assert.Equal(RemapResult.Remapped, result);
        Assert.Equal(fileTarget + ".protected.patch", remapped);
    }

    [Fact]
    public void FileRemap_RulesObservePatchSuffix()
    {
        string originalTarget = Path.Combine("Runtime", "GfxDevice", "GpuProgram.cpp");
        string fileTarget = Path.Combine("Runtime", "GfxDevice", "GpuProgramParameters.cpp");
        Dictionary<string, string> settings = new()
        {
            ["RemapTarget"] = fileTarget,
            ["RemapIf"] = @"NameMatches:\.protected\.patch$",
        };
        ConfigSection section = new(settings, originalTarget);

        RemapResult result = section.Remap(originalTarget, out string remapped, ".protected.patch");

        Assert.Equal(RemapResult.Remapped, result);
        Assert.Equal(fileTarget + ".protected.patch", remapped);
    }

    [Fact]
    public void FileRemap_CanResolveOriginalPatchPathFromMappedTarget()
    {
        string originalTarget = Path.Combine("Runtime", "GfxDevice", "GpuProgram.cpp");
        string fileTarget = Path.Combine("Runtime", "GfxDevice", "GpuProgramParameters.cpp");
        Dictionary<string, string> settings = new()
        {
            ["RemapTarget"] = fileTarget,
            ["RemapIf"] = "Always",
        };
        ConfigSection section = new(settings, originalTarget);

        bool remapped = section.TryReverseFileRemap(fileTarget, out string patchTarget, ".patch");

        Assert.True(remapped);
        Assert.Equal(originalTarget, patchTarget);
    }
}
