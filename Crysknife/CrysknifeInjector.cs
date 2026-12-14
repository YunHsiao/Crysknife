// SPDX-FileCopyrightText: Yun Hsiao Wu <yunhsiaow@gmail.com>
// SPDX-License-Identifier: MIT

namespace Crysknife;

[Flags]
public enum JobType
{
    None = 0x0,
    Clear = 0x1,
    Apply = 0x2,
    Generate = 0x4,
}

[Flags]
public enum JobOptions
{
    None = 0x0,
    Link = 0x1,
    Force = 0x2,
    DryRun = 0x4,
    Protected = 0x8,
    TreatPatchAsFile = 0x10,
}

public enum IncrementalMode
{
    // All version-relevant patches will be updated
    // Default, Recommended for latest engine version
    Disabled,
    // Only changed or version-specific patches will be updated
    // Recommended for any other engine versions
    Enabled,
    // Only changed patches will be updated
    // Recommended for in-house engine repos
    Aggressive
}

public class Injector
{
    // PatchPath is from SourcePatch folder
    private bool ProcessPatch(JobType Job, string PatchPath, string TargetPath, ConfigSystem Config)
    {
        PatcherInstance.Injection = Config.PatchRegex.Injection;
        PatcherInstance.CommentTag = Config.TagPacker.Format.Tag;
        PatcherInstance.Variables = Config.Variables;
        PatcherInstance.CurrentPatch = PatchPath;

        var tagless = TargetPath.EndsWith(".tagless");
        if (tagless)
            TargetPath = TargetPath[..^8];

        // The target file have to exist
        if (!File.Exists(TargetPath))
        {
            // We may encounter files that only exists in specific engine versions
            // If so it is perfectly okay
            var Patches = PatcherInstance.Load();
            if (Patches.HasAnyActivePatch())
                Logger.Warning($"Skipped patch: {TargetPath} does not exist!");
            return true;
        }

        var CurrentContent = File.ReadAllText(TargetPath);
        string LocalContent = Utils.UnifyLineEndings(CurrentContent);
        if (LocalContent.Contains(Patcher.ConflictEnd, StringComparison.Ordinal))
        {
            Logger.Error($"Resolve the existing Crysknife conflict in '{TargetPath}' before processing it again.");
            return false;
        }
        string TargetContent = Config.PatchRegex.ClearResiduals(LocalContent);
        var ClearedTarget = Config.PatchRegex.Unpatch(TargetContent);
        bool HasConflicts = false;

        if (Job.HasFlag(JobType.Generate) && Job.HasFlag(JobType.Clear)) Generate();
        if (Job.HasFlag(JobType.Clear) && !Clear()) return false;
        if (Job.HasFlag(JobType.Apply)) Apply();
        if (Job.HasFlag(JobType.Generate) && !Job.HasFlag(JobType.Clear) && !HasConflicts) Generate();
        return !HasConflicts;

        void Generate()
        {
            if (tagless) return; // Nothing to generate for tagless files

            var Patches = PatcherInstance.Generate(ClearedTarget, TargetContent);

            if (!Patches.IsValid())
            {
                if (!AutoClearConfirm.HasFlag(Utils.ConfirmResult.ForAll))
                {
                    AutoClearConfirm = Utils.PromptToConfirm($"Couldn't find any patch from '{TargetPath}', remove?");
                }
                if (AutoClearConfirm.HasFlag(Utils.ConfirmResult.Yes))
                {
                    UnregisterSourcePatch(Config, TargetPath);
                    return;
                }
            }

            if (!PatcherInstance.Save(Patches)) return;

            Logger.Action($"Patch updated: {PatchPath}");
        }

        bool Clear()
        {
            if (ClearedTarget.Length == TargetContent.Length) return true;
            if (!Utils.FileAccessGuard(() => File.WriteAllText(TargetPath, Utils.UnifyLineEndings(ClearedTarget, OutputCrlf)), TargetPath)) return false;
            Logger.Warning($"Patch removed from: {TargetPath}");
            LocalContent = TargetContent = ClearedTarget;
            return true;
        }

        void Apply()
        {
            var Patches = PatcherInstance.Load();
            if (!Patches.IsValid()) return;

            PatchApplyStatus Status = PatcherInstance.Apply(Patches, ClearedTarget, out string Patched, LocalContent);
            HasConflicts = Status == PatchApplyStatus.Conflicted;
            var FinalContent = Utils.UnifyLineEndings(Patched, OutputCrlf);
            if (Status == PatchApplyStatus.Skipped || (Patched.Equals(TargetContent, StringComparison.Ordinal) &&
                (!Options.HasFlag(JobOptions.Force) || FinalContent.Equals(CurrentContent, StringComparison.Ordinal)))) return;

            if (TargetContent.Length != ClearedTarget.Length)
            {
                // Apply op is potentially dangerous: Confirm before overriding any new contents.
                if (!OverrideConfirm.HasFlag(Utils.ConfirmResult.ForAll))
                {
                    OverrideConfirm = Utils.PromptToConfirm($"New patches detected for already patched file '{TargetPath}', override?");
                }
                if (OverrideConfirm.HasFlag(Utils.ConfirmResult.No)) return;
            }

            if (Utils.FileAccessGuard(() => File.WriteAllText(TargetPath, FinalContent), TargetPath))
            {
                if (HasConflicts)
                {
                    Logger.Error($"Patch conflict: resolve the marked changes in '{TargetPath}'.");
                    return;
                }
                Logger.Action($"Patched: {TargetPath}");
                TargetContent = Patched;
                ClearedTarget = Config.PatchRegex.Unpatch(TargetContent);
            }
        }
    }

    // SrcPath is from SourcePatch folder
    private void ProcessFile(JobType Job, string SrcPath, string DstPath, ConfigSystem Config)
    {
        var Exists = File.Exists(DstPath);
        var IsSymLink = Exists && new FileInfo(DstPath).Attributes.HasFlag(FileAttributes.ReparsePoint);
        var SourceContent = Utils.ApplyNewFileTag(Config.TagPacker, Config.Variables, File.ReadAllText(SrcPath));
        var TargetContent = Exists ? Utils.UnifyLineEndings(File.ReadAllText(DstPath)) : string.Empty;
        var UpToDate = Exists && !IsSymLink && SourceContent == TargetContent;

        if (Job.HasFlag(JobType.Generate) && !IsSymLink && !UpToDate)
        {
            if (!Exists)
            {
                if (!AutoClearConfirm.HasFlag(Utils.ConfirmResult.ForAll))
                {
                    AutoClearConfirm = Utils.PromptToConfirm($"Couldn't find target '{DstPath}', remove file from source patch?");
                }
                if (AutoClearConfirm.HasFlag(Utils.ConfirmResult.Yes))
                {
                    File.Delete(SrcPath);
                    Logger.Warning($"Source file removed: {SrcPath}");
                }
            }
            else if (Utils.FileAccessGuard(() => File.WriteAllText(SrcPath, Utils.StripNewFileTag(Config.TagPacker, Config.Variables, TargetContent)), SrcPath))
            {
                Logger.Action($"Copied back: {SrcPath} <- {DstPath}");
                SourceContent = TargetContent;
                UpToDate = true;
            }
        }

        if (Job.HasFlag(JobType.Clear) && Exists)
        {
            Utils.FileAccessGuard(() => File.Delete(DstPath), DstPath);
            Logger.Warning($"{(IsSymLink ? "Link" : "File")} removed: {DstPath}");
            Exists = IsSymLink = UpToDate = false;
        }

        if (Job.HasFlag(JobType.Apply))
        {
            var ShouldBeSymLink = Options.HasFlag(JobOptions.Link);
            if (UpToDate || IsSymLink && ShouldBeSymLink) return;

            if (Exists)
            {
                // Apply op is potentially dangerous: Confirm before overriding any new contents.
                if (!OverrideConfirm.HasFlag(Utils.ConfirmResult.ForAll))
                {
                    OverrideConfirm = Utils.PromptToConfirm($"Override existing file {DstPath}?");
                }
                if (OverrideConfirm.HasFlag(Utils.ConfirmResult.No)) return;
            }
            else
            {
                Utils.EnsureParentDirectoryExists(DstPath);
            }

            if (ShouldBeSymLink ?
                Utils.FileAccessGuard(() => File.CreateSymbolicLink(DstPath, SrcPath), DstPath) :
                Utils.FileAccessGuard(() => File.WriteAllText(DstPath, Utils.UnifyLineEndings(SourceContent, OutputCrlf)), DstPath))
            {
                Logger.Action($"{(ShouldBeSymLink ? "Linked" : "Copied")}: {SrcPath} -> {DstPath}");
            }
        }
    }

    private void RegisterSourcePatch(ConfigSystem Config, string InputPaths)
    {
        var PatchedPaths = new List<string>();

        foreach (var InputPath in InputPaths.Split())
        {
            if (Path.GetExtension(InputPath) != string.Empty)
            {
                var FilePath = InputPath;
                if (!File.Exists(FilePath)) FilePath = Path.Combine(Utils.GetSourceDirectory(), FilePath);
                if (!File.Exists(FilePath)) continue;
                PatchedPaths.Add(FilePath);
            }
            else
            {
                var DirPath = InputPath;
                if (!Directory.Exists(DirPath)) DirPath = Path.Combine(Utils.GetSourceDirectory(), DirPath);
                if (!Directory.Exists(DirPath)) continue;
                PatchedPaths.AddRange(Directory.GetFiles(DirPath, "*", new EnumerationOptions
                    { RecurseSubdirectories = true }).Where(Utils.CanBePatched));
            }
        }

        foreach (var PatchedPath in PatchedPaths)
        {
            var RelativePath = Path.GetRelativePath(Utils.GetSourceDirectory(), PatchedPath);

            // Register any file starts with the plugin name
            if (Path.GetFileName(PatchedPath).StartsWith(Path.GetFileName(Config.PluginName)))
            {
                Config.TryReverseFileRemap(RelativePath, out string SourceRelativePath);
                string SourcePath = Path.Combine(Utils.GetPatchDirectory(Config.PluginName), SourceRelativePath);
                if (File.Exists(SourcePath)) continue;
                Register(SourcePath);
                continue;
            }

            // Or new patched files
            string DirectPatchPath = Path.Combine(Utils.GetPatchDirectory(Config.PluginName), RelativePath + PatcherInstance.DefaultExtension);
            if (File.Exists(DirectPatchPath) || !Config.TagPacker.HasAnyMatch(Utils.UnifyLineEndings(File.ReadAllText(PatchedPath)))) continue;

            Config.TryReverseFileRemap(RelativePath, out string PatchRelativePath, PatcherInstance.DefaultExtension);
            string PatchPath = Path.Combine(Utils.GetPatchDirectory(Config.PluginName), PatchRelativePath + PatcherInstance.DefaultExtension);
            if (!File.Exists(PatchPath)) Register(PatchPath);
        }

        static void Register(string PatchPath)
        {
            Directory.GetParent(PatchPath)?.Create();
            File.Create(PatchPath).Close();
            Logger.Action($"New source patch registered: {PatchPath}");
        }
    }

    private void UnregisterSourcePatch(ConfigSystem Config, string InputPaths)
    {
        var PatchedPaths = new List<string>();

        foreach (var InputPath in InputPaths.Split())
        {
            if (Path.GetExtension(InputPath) != string.Empty)
            {
                var FilePath = InputPath;
                if (!File.Exists(FilePath)) FilePath = Path.Combine(Utils.GetSourceDirectory(), FilePath);
                if (!File.Exists(FilePath)) continue;
                PatchedPaths.Add(FilePath);
            }
            else
            {
                var DirPath = InputPath;
                if (!Directory.Exists(DirPath)) DirPath = Path.Combine(Utils.GetSourceDirectory(), DirPath);
                if (!Directory.Exists(DirPath)) continue;
                PatchedPaths.AddRange(Directory.GetFiles(DirPath, "*", new EnumerationOptions
                    { RecurseSubdirectories = true }).Where(Utils.CanBePatched));
            }
        }

        foreach (var PatchedPath in PatchedPaths)
        {
            var RelativePath = Path.GetRelativePath(Utils.GetSourceDirectory(), PatchedPath);
            Config.TryReverseFileRemap(RelativePath, out string PatchRelativePath, PatcherInstance.DefaultExtension);
            string PatchPath = Path.Combine(Config.PatchDirectory, PatchRelativePath + PatcherInstance.DefaultExtension);
            if (!File.Exists(PatchPath)) continue;

            if (ProcessPatch(JobType.Clear, PatchPath, PatchedPath, Config))
            {
                File.Delete(PatchPath);
                Logger.Warning($"Patch file deleted: {PatchPath}");
            }
        }
    }

    private void Process(ConfigSystem Config, JobType Job)
    {
        var Patches = new HashSet<string>();

        foreach (var SrcPath in Directory.GetFiles(Config.PatchDirectory, "*", new EnumerationOptions { RecurseSubdirectories = true }))
        {
            if (!SrcPath.Contains(InclusiveFilter) || SrcPath.Contains(ExclusiveFilter)) continue;

            var RelativePath = Path.GetRelativePath(Config.PatchDirectory, SrcPath);
            if (RelativePath.EndsWith(".patch", StringComparison.OrdinalIgnoreCase)) // Patch existing files
            {
                Patches.Add(Patcher.GetSourcePath(RelativePath));
            }
            else if (Config.Remap(RelativePath, out var DstRelativePath))
            {
                var OutputPath = Path.GetFullPath(Path.Combine(Utils.GetSourceDirectory(), DstRelativePath));

                // When dry running, sync with original output path unconditionally
                if (Options.HasFlag(JobOptions.DryRun) && RelativePath != DstRelativePath)
                {
                    Utils.EnsureParentDirectoryExists(OutputPath);
                    var OriginalDstPath = Path.Combine(Utils.GetSourceDirectory(), RelativePath);
                    if (File.Exists(OriginalDstPath)) Utils.FileAccessGuard(() => File.Copy(OriginalDstPath, OutputPath, true), OutputPath);
                    else Utils.FileAccessGuard(() => File.Delete(OutputPath), OutputPath);
                }

                ProcessFile(Job, SrcPath, OutputPath, Config);
            }
        }

        foreach (var RelativePath in Patches)
        {
            if (!Config.Remap(RelativePath, out var NewRelativePath, PatcherInstance.DefaultExtension)) continue;

            var PatchPath = Path.Combine(Config.PatchDirectory, RelativePath);
            var SourcePath = Path.GetFullPath(Path.Combine(Utils.GetSourceDirectory(), NewRelativePath));

            if (Options.HasFlag(JobOptions.TreatPatchAsFile))
            {
                foreach (var PatchSuffix in Patcher.Extensions)
                {
                    var PatchFilePath = PatchPath + PatchSuffix;
                    if (File.Exists(PatchFilePath)) ProcessFile(Job, PatchFilePath, SourcePath + PatchSuffix, Config);
                }
                continue;
            }
            var OriginalSourcePath = Path.Combine(Utils.GetSourceDirectory(), RelativePath);

            // When remapping patches, sync from original source if not exist
            if (OriginalSourcePath != SourcePath && File.Exists(OriginalSourcePath))
            {
                Utils.EnsureParentDirectoryExists(SourcePath);
                if (!File.Exists(SourcePath) || Options.HasFlag(JobOptions.DryRun))
                {
                    Utils.FileAccessGuard(() =>
                    {
                        if (File.Exists(SourcePath)) File.Delete(SourcePath);
                        File.Copy(OriginalSourcePath, SourcePath);
                    }, SourcePath);
                }
            }

            ProcessPatch(Job, PatchPath, SourcePath, Config);
        }

        Logger.Info($"{Job} job done: {Config.PatchDirectory} <=> {Utils.GetSourceDirectory()}");
    }

    private IncrementalMode GetDefaultIncrementalMode()
    {
        return DefaultConfig.RepoType switch
        {
            RepositoryType.Release => IncrementalMode.Disabled,
            RepositoryType.Stock => IncrementalMode.Enabled,
            RepositoryType.Internal => IncrementalMode.Aggressive,
            _ => throw new ArgumentOutOfRangeException()
        };
    }

    private readonly JobOptions Options;
    private readonly ConfigSystem DefaultConfig;
    private readonly Patcher PatcherInstance;

    private readonly bool OutputCrlf;
    private string PrivateInclusiveFilter = string.Empty;
    private string PrivateExclusiveFilter = "NonExist";
    private Utils.ConfirmResult OverrideConfirm;
    private Utils.ConfirmResult AutoClearConfirm = Utils.ConfirmResult.NotDecided;


    ////////////////////////////////////////////////////////////////////////////////////////////////////

    public Injector(string PluginName, string VariableOverrides, JobOptions Options)
    {
        this.Options = Options;

        if (Options.HasFlag(JobOptions.DryRun)) VariableOverrides = string.Join(',', "CRYSKNIFE_DRY_RUN=1", VariableOverrides);
        DefaultConfig = ConfigSystem.Create(Utils.UnifySeparators(PluginName), VariableOverrides);

        PatcherInstance = new Patcher(Options.HasFlag(JobOptions.Protected), GetDefaultIncrementalMode());
        DefaultConfig.Dispatch(Config => PatcherInstance.Packers.Add(Config.TagPacker), false); // Always pack all dependent plugins

        OutputCrlf = DefaultConfig.OutputCrlf;
        Utils.SetPatchableExtensions(DefaultConfig.PatchableExtensions);

        OverrideConfirm = Options.HasFlag(JobOptions.Force) ? Utils.ConfirmResult.Yes | Utils.ConfirmResult.ForAll : Utils.ConfirmResult.NotDecided;
    }

    public IncrementalMode IncrementalMode
    {
        get => PatcherInstance.Incremental;
        set => PatcherInstance.Incremental = value;
    }
    public short PatchContextLength
    {
        get => PatcherInstance.PatchContextLength;
        set => PatcherInstance.PatchContextLength = value;
    }
    public float MatchContentTolerance
    {
        get => PatcherInstance.MatchContentTolerance;
        set => PatcherInstance.MatchContentTolerance = value;
    }
    public int MatchLineTolerance
    {
        get => PatcherInstance.MatchLineTolerance;
        set => PatcherInstance.MatchLineTolerance = value;
    }
    public string InclusiveFilter
    {
        get => PrivateInclusiveFilter;
        set => PrivateInclusiveFilter = Utils.UnifySeparators(value);
    }
    public string ExclusiveFilter
    {
        get => PrivateExclusiveFilter;
        set => PrivateExclusiveFilter = Utils.UnifySeparators(value);
    }

    public void RegisterSourcePatch(string InputPaths)
    {
        DefaultConfig.Dispatch(Config => RegisterSourcePatch(Config, InputPaths), true);
    }

    public void UnregisterSourcePatch(string InputPaths)
    {
        DefaultConfig.Dispatch(Config => UnregisterSourcePatch(Config, InputPaths), false);
    }

    public static void Init(string RootDirectory)
    {
        Utils.Init(RootDirectory);
        ConfigSystem.Init();
    }

    public void GenerateSetupScripts()
    {
        ProjectSetup.Generate(DefaultConfig.PluginName);
    }

    public static string CamelCaseToSnakeCase(string Value)
    {
        return Utils.CamelCaseToSnakeCase(Value);
    }

    public void Process(JobType Job)
    {
        DefaultConfig.Dispatch(Config => Process(Config, Job), Job != JobType.Clear);
    }
}
