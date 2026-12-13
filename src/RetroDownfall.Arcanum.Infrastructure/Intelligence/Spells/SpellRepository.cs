using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetroDownfall.Arcanum.Core.Configuration;
using RetroDownfall.Arcanum.Core.Guild;
using RetroDownfall.Arcanum.Core.Environment;
using RetroDownfall.Arcanum.Core.Security;
using RetroDownfall.Arcanum.Core.Intelligence;
using RetroDownfall.Arcanum.Core.Tower;
using RetroDownfall.Arcanum.Core.Intelligence.Spells;
using RetroDownfall.Arcanum.Core.Mcp;
using RetroDownfall.Arcanum.Core.Primitives;
using RetroDownfall.Arcanum.Core.Storage;
using RetroDownfall.Arcanum.Infrastructure.Caching;
using RetroDownfall.Arcanum.Infrastructure.Security;
using RetroDownfall.Arcanum.Infrastructure.Workspaces;

namespace RetroDownfall.Arcanum.Infrastructure.Intelligence.Spells;

internal sealed partial class SpellRepository : ISpellRepository
{
    /// <summary>
    /// Operator-facing text for every <c>Spell.WriteFailed</c> envelope. Raw exception messages
    /// name absolute server paths, so the exception detail stays in the structured log the same
    /// catch block writes and the API answers with this fixed sentence instead. Mirrors
    /// <c>PhysicalFileSystemWriter</c>'s I/O write message.
    /// </summary>
    private const string WriteFailedMessage = "The spell could not be written. See server logs.";

    /// <summary>
    /// The most script files one spell bundle carries, for export and import alike, so a bundle one side can
    /// emit the other can take back. The byte envelope (per file and aggregate) already bounds what the
    /// scripts weigh; this bounds how many directory entries a bundle of tiny files can create.
    /// </summary>
    internal const int MaxSpellScriptCount = 64;

    /// <summary>The longest the summary read-back after a spell has been published may take.</summary>
    private static readonly TimeSpan PublishedSummaryReadTimeout = TimeSpan.FromSeconds(30);

    private static readonly Regex ValidNameRegex = ValidNamePattern();

    private readonly ILogger<SpellRepository> _logger;

    private readonly KeyedLock<string> _workspaceLocks = new(StringComparer.Ordinal);

    private readonly IServiceScopeFactory _scopeFactory;

    private readonly IMcpConnectionManager _mcpManager;

    private readonly SpellSearchService _searchService;

    private readonly IOptionsMonitor<ArcanumSettings> _settingsMonitor;

    /// <summary>
    /// Deterministic test seam invoked right after a staged spell directory has been moved into place and
    /// before anything is read back, so a test can cancel the caller at the one instant the spell is
    /// already published.
    /// </summary>
    internal Action? AfterSpellDirectoryPublishedForTests { get; set; }

    /// <summary>
    /// Deterministic test seam invoked once per mutating call, immediately before its first write: after the
    /// staging directory exists for create, clone and import, and before the in-place replace for update and
    /// for version create and update. A test cancels the caller here, while nothing has been published or
    /// replaced yet.
    /// </summary>
    internal Action? BeforeFirstSpellWriteForTests { get; set; }

    public SpellRepository(
        ILogger<SpellRepository> logger,
        IServiceScopeFactory scopeFactory,
        IMcpConnectionManager mcpManager,
        IOptionsMonitor<ArcanumSettings> settingsMonitor)
    {
        _logger = logger;

        _scopeFactory = scopeFactory;

        _mcpManager = mcpManager;

        _searchService = new SpellSearchService(settingsMonitor);

        _settingsMonitor = settingsMonitor;
    }

    private long GetMaxSpellFileSizeBytes() =>
        ArcanumSettingClamps.EffectiveSpellMaxFileSizeBytes();

    private int GetMaxSpellDeclaredTools() =>
        ArcanumSettingClamps.MaxDeclaredTools(ArcanumRuntimeDefaults.Spells.MaxDeclaredTools);

    private static WorkspaceMutationPlan PrepareSpellCreation(string workspaceRoot, string spellsRoot, string spellDirectory)
    {
        WorkspaceMutationPlan plan = new(workspaceRoot);

        plan.Add(spellDirectory, GuildPathScopeKind.Subtree);

        plan.ArtifactChild(spellsRoot, "spell-stage", GuildPathScopeKind.Subtree, ".staging-");

        return plan;
    }

    private static WorkspaceMutationPlan PrepareSpellFiles(string workspaceRoot, string directory, IReadOnlyList<string> files)
    {
        WorkspaceMutationPlan plan = new(workspaceRoot);

        foreach (string file in files)
        {
            plan.Add(file);

            if (OperatingSystem.IsWindows())
            {
                plan.Artifact(file, "spell-temp");
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            plan.ArtifactChild(directory, "spell-stage", GuildPathScopeKind.Subtree, ".staging-");
        }

        return plan;
    }

    private sealed class MetadataMutation(string workspaceRoot) : IDisposable
    {
        public void Dispose() => SpellScanner.InvalidateMetadata(workspaceRoot);
    }

    public async Task<SpellSummary[]> ListAsync(string? workingDirectory, CancellationToken ct)
    {
        IReadOnlyList<SpellSummary> summaries = await SpellScanner
            .ScanSummariesAsync(
                workingDirectory,
                ct,
                GetMaxSpellFileSizeBytes(),
                ArcanumRuntimeDefaults.Spells.MetadataScanCacheTtlSeconds)
            .ConfigureAwait(false);

        return summaries.ToArray();
    }

    public async Task<SpellDetail?> GetAsync(string name, string? workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        IReadOnlyList<SpellMetadata> metadata = await SpellScanner
            .ScanMetadataAsync(
                workingDirectory,
                ct,
                GetMaxSpellFileSizeBytes(),
                ArcanumRuntimeDefaults.Spells.MetadataScanCacheTtlSeconds)
            .ConfigureAwait(false);

        SpellMetadata? match = metadata.FirstOrDefault(
            spell => string.Equals(
                spell.Name,
                name.Trim(),
                StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            return null;
        }

        ParsedSpell? spell = await SpellScanner.LoadFullAsync(
            match,
            workingDirectory,
            ct,
            GetMaxSpellFileSizeBytes(),
            GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        return spell is null
            ? null
            : ToDetail(spell, workingDirectory);
    }

    public async Task<Result> CreateAsync(string? workingDirectory, CreateSpellRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Result.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to create spells."));
        }

        string? nameError = ValidateName(request.Name);

        if (nameError is not null)
        {
            return Result.Failure(new Error(ErrorCodes.Spell.InvalidName, nameError));
        }

        string trimmedName = request.Name.Trim();

        string workspaceRoot = workingDirectory.Trim();

        // The snapshot every decision below rests on is read under the write lock, so a concurrent mutator
        // cannot change the workspace between the read and the write that depends on it.
        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        if (FindByName(allSpells, trimmedName) is ParsedSpell existing)
        {
            if (IsBuiltinSpell(existing))
            {
                return Result.Failure(new Error("Spell.DuplicateName", "A built-in spell with that name already exists."));
            }

            return Result.Failure(new Error("Spell.DuplicateName", "A workspace spell with that name already exists."));
        }

        if (FindBuiltinByName(allSpells, trimmedName) is not null)
        {
            return Result.Failure(new Error("Spell.DuplicateName", "A built-in spell with that name already exists."));
        }

        string? frontmatterError = SpellFrontmatterValidator.ValidateCreate(request);

        if (frontmatterError is not null)
        {
            return Result.Failure(new Error("Spell.InvalidFrontmatter", frontmatterError));
        }

        SpellSettings spellSettings = ArcanumRuntimeDefaults.Spells;

        int maxDeclaredTools = ArcanumSettingClamps.MaxDeclaredTools(spellSettings.MaxDeclaredTools);

        string? skillBoundsError = SkillJsonBoundsValidator.ValidateCreate(request, maxDeclaredTools);

        if (skillBoundsError is not null)
        {
            return Result.Failure(new Error("Spell.InvalidSkillJson", skillBoundsError));
        }

        if (string.IsNullOrWhiteSpace(request.SystemPrompt) && string.IsNullOrWhiteSpace(request.Template))
        {
            _logger.LogWarning(
                "Creating spell '{SpellName}' without systemPrompt or template.",
                trimmedName);
        }

        string spellsRoot = Path.Combine(workspaceRoot, "spells");

        string spellDir = Path.Combine(spellsRoot, trimmedName);

        string spellFile = Path.Combine(spellDir, "SPELL.md");

        string content;

        bool hasStructured = SkillJsonIO.HasStructuredFields(request);

        if (hasStructured
            && string.IsNullOrWhiteSpace(request.Body)
            && string.IsNullOrWhiteSpace(request.SystemPrompt)
            && string.IsNullOrWhiteSpace(request.Template))
        {
            content = SpellMarkdownGenerator.GenerateFromCreateRequest(trimmedName, request);
        }
        else
        {
            content = SpellFileParser.FormatCreate(trimmedName, request);
        }

        WorkspaceMutationPlan physicalPlan = PrepareSpellCreation(workspaceRoot, spellsRoot, spellDir);

        Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

        if (physicalAdmission.IsFailure)
        {
            return physicalAdmission.Error;
        }

        await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

        using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

        try
        {
            using SpellDirectory parent = SpellDirectory.Open(workspaceRoot, spellsRoot, create: true);

            using SpellDirectory staging = parent.CreateStaging();

            BeforeFirstSpellWriteForTests?.Invoke();

            await staging.WriteTextAsync("SPELL.md", content, ct).ConfigureAwait(false);

            if (hasStructured)
            {
                SkillMetadata metadata = SkillJsonIO.BuildMetadataFromCreate(trimmedName, request);

                await SkillJsonIO.WriteAsync(staging, metadata, ct).ConfigureAwait(false);
            }

            if (Directory.Exists(spellDir))
            {
                return Result.Failure(new Error("Spell.DuplicateName", "A workspace spell with that name already exists."));
            }

            staging.Publish(Path.GetFileName(spellDir));

            return Result.Success();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create spell {SpellName} at {SpellPath}", trimmedName, spellFile);

            return Result.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
    }

    public async Task<Result> UpdateAsync(string name, string? workingDirectory, UpdateSpellRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Result.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to update spells."));
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string trimmedName = name.Trim();

        string workspaceRoot = workingDirectory.Trim();

        // Read-modify-write: the spell is read under the write lock, so two updates that arrive together each
        // build on the other's result instead of both rewriting the same stale snapshot.
        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        ParsedSpell? workspaceSpell = FindWorkspaceSpell(allSpells, trimmedName, workingDirectory);

        if (workspaceSpell is null)
        {
            if (FindBuiltinByName(allSpells, trimmedName) is not null)
            {
                return Result.Failure(new Error(ErrorCodes.Spell.BuiltinReadOnly, "Built-in spells cannot be modified."));
            }

            return Result.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string? frontmatterError = SpellFrontmatterValidator.ValidateUpdate(request);

        if (frontmatterError is not null)
        {
            return Result.Failure(new Error("Spell.InvalidFrontmatter", frontmatterError));
        }

        SpellSettings spellSettings = ArcanumRuntimeDefaults.Spells;

        int maxDeclaredTools = ArcanumSettingClamps.MaxDeclaredTools(spellSettings.MaxDeclaredTools);

        string? skillBoundsError = SkillJsonBoundsValidator.ValidateUpdate(request, maxDeclaredTools);

        if (skillBoundsError is not null)
        {
            return Result.Failure(new Error("Spell.InvalidSkillJson", skillBoundsError));
        }

        string content = SpellFileParser.FormatUpdate(workspaceSpell, request);

        WorkspaceMutationPlan physicalPlan = PrepareSpellFiles(workspaceRoot, workspaceSpell.DirectoryPath,
            SkillJsonIO.HasStructuredFields(request) || workspaceSpell.SkillMetadata is not null
                ? [workspaceSpell.FilePath, Path.Combine(workspaceSpell.DirectoryPath, SkillJsonIO.CanonicalFileName)]
                : [workspaceSpell.FilePath]);

        Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

        if (physicalAdmission.IsFailure)
        {
            return physicalAdmission.Error;
        }

        await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

        using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

        bool specReplaced = false;

        SpellDirectory? directory = null;

        try
        {
            directory = SpellDirectory.Open(workspaceRoot, workspaceSpell.DirectoryPath);

            BeforeFirstSpellWriteForTests?.Invoke();

            await directory.WriteTextAsync(Path.GetFileName(workspaceSpell.FilePath), content, ct).ConfigureAwait(false);

            specReplaced = true;

            if (SkillJsonIO.HasStructuredFields(request) || workspaceSpell.SkillMetadata is not null)
            {
                SkillMetadata metadata = SkillJsonIO.MergeMetadata(workspaceSpell, request);

                // SPELL.md has been replaced, so the sidecar that describes it is finished whatever the caller
                // does now: a cancellation between the two files would leave one spell half updated.
                await SkillJsonIO.WriteAsync(directory, metadata, CancellationToken.None).ConfigureAwait(false);
            }

            return Result.Success();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update spell {SpellName} at {SpellPath}", trimmedName, workspaceSpell.FilePath);

            // The caller is being told the update did not happen, so a SPELL.md that already holds the new
            // content is put back rather than left disagreeing with the sidecar the failed write was to update.
            if (specReplaced)
            {
                await RestoreSpellFileAsync(directory!, Path.GetFileName(workspaceSpell.FilePath), workspaceSpell.FullContent).ConfigureAwait(false);
            }

            return Result.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
        finally
        {
            directory?.Dispose();
        }
    }

    public async Task<Result> DeleteAsync(string name, string? workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Result.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to delete spells."));
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            return Result.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string trimmedName = name.Trim();

        string workspaceRoot = workingDirectory.Trim();

        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        ParsedSpell? workspaceSpell = FindWorkspaceSpell(allSpells, trimmedName, workingDirectory);

        if (workspaceSpell is null)
        {
            if (FindBuiltinByName(allSpells, trimmedName) is not null)
            {
                return Result.Failure(new Error(ErrorCodes.Spell.BuiltinReadOnly, "Built-in spells cannot be deleted."));
            }

            return Result.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        try
        {
            if (!TryResolveDeleteTarget(workspaceRoot, trimmedName, workspaceSpell, out string spellDirectory, out Error deleteError))
            {
                return Result.Failure(deleteError);
            }

            WorkspaceMutationPlan physicalPlan = new(workspaceRoot);

            physicalPlan.Add(spellDirectory, GuildPathScopeKind.Subtree);

            Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

            if (physicalAdmission.IsFailure)
            {
                return physicalAdmission.Error;
            }

            await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

            using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

            using SpellDirectory directory = SpellDirectory.Open(workspaceRoot, spellDirectory);

            BeforeFirstSpellWriteForTests?.Invoke();

            directory.Delete();

            return Result.Success();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete spell {SpellName} at {SpellPath}", trimmedName, workspaceSpell.FilePath);

            return Result.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
    }

    public async Task<SpellSummary[]> SearchAsync(SpellSearchQuery query, CancellationToken ct)
    {
        IReadOnlyList<Campaign> campaigns = query.Campaigns;

        if (campaigns.Count == 0 && query.CampaignId is null)
        {
            await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();

            ICampaignRepository campaignRepository =
                scope.ServiceProvider.GetRequiredService<ICampaignRepository>();

            ListPageResult<Campaign> page = await campaignRepository
                .ListAsync(typeFilter: null, limit: ArcanumSettingClamps.ListQueryLimit(10_000), cancellationToken: ct)
                .ConfigureAwait(false);

            campaigns = page.Items;
        }

        SpellSearchQuery enriched = query with { Campaigns = campaigns };

        return await _searchService.SearchAsync(enriched, ct).ConfigureAwait(false);
    }

    public async Task<SpellValidationResultDto> ValidateAsync(string name, string? workingDirectory, CancellationToken ct)
    {
        var errors = new List<string>();

        var warnings = new List<string>();

        SpellDetail? detail = await GetAsync(name, workingDirectory, ct).ConfigureAwait(false);

        if (detail is null)
        {
            errors.Add("Spell was not found.");

            return new SpellValidationResultDto(false, errors.ToArray(), warnings.ToArray());
        }

        if (detail.InputSchema is not null && !IsValidJsonObject(detail.InputSchema))
        {
            errors.Add("InputSchema is not a valid JSON object.");
        }

        if (detail.OutputSchema is not null && !IsValidJsonObject(detail.OutputSchema))
        {
            errors.Add("OutputSchema is not a valid JSON object.");
        }

        if (detail.DeclaredTools is { Length: > 0 })
        {
            IReadOnlyList<string> toolNames = await GetMcpToolNamesAsync(workingDirectory, ct).ConfigureAwait(false);

            HashSet<string> available = new(toolNames, StringComparer.OrdinalIgnoreCase)
            {
                ArcanumBuiltInToolNames.GetLocalSystemTime,
                ArcanumBuiltInToolNames.GetArcanumSystemInfo,
            };

            ArcanumSettings settings = _settingsMonitor.CurrentValue;

            if (settings.ResolveWebBrowsing().Enabled)
            {
                available.Add(ArcanumBuiltInToolNames.WebSearch);

                available.Add(ArcanumBuiltInToolNames.ReadUrl);
            }

            if (detail.DeclaredTools.Contains(ArcanumBuiltInToolNames.RunSpellScript, StringComparer.OrdinalIgnoreCase)
                && (HostProcessToolPolicy.AllowsUnrestrictedForegroundExecution
                    || HostProcessToolPolicy.AreAllowed(ArcanumEnvironment.ResolveEdition(settings.Edition))))
            {
                IReadOnlyList<ParsedSpell> spells = await SpellScanner.ScanAsync(workingDirectory, ct,
                    GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

                ParsedSpell? primary = spells.FirstOrDefault(spell => spell.FilePath == detail.FilePath);

                if (primary is not null)
                {
                    ResolvedSpell resolved = await SpellDependencyResolver.ResolveAsync(primary, workingDirectory,
                        GetMaxSpellFileSizeBytes(), ct, _logger).ConfigureAwait(false);

                    if (primary.AvailableScripts.Count > 0 || resolved.Resonants.Any(static spell => spell.AvailableScripts.Count > 0))
                        available.Add(ArcanumBuiltInToolNames.RunSpellScript);
                }
            }

            foreach (ToolNameDiagnostic diagnostic in ToolNameDiagnostics.Diagnose(detail.DeclaredTools, available))
            {
                if (diagnostic.Kind == ToolNameDiagnosticKind.Removed) errors.Add(diagnostic.Message);
                else warnings.Add(diagnostic.Message);
            }
        }

        if (detail.Dependencies is { Length: > 0 })
        {
            SpellSummary[] all = await SearchAsync(
                new SpellSearchQuery(null, null, null, null, null, workingDirectory, []),
                ct).ConfigureAwait(false);

            HashSet<string> names = new(all.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);

            foreach (string dep in detail.Dependencies)
            {
                if (!names.Contains(dep))
                {
                    errors.Add($"Dependency '{dep}' was not found in the spell catalog.");
                }
            }
        }

        return new SpellValidationResultDto(errors.Count == 0, errors.ToArray(), warnings.ToArray());
    }

    public async Task<IReadOnlyList<(string Name, SpellExportDto? Export)>> ExportAllAsync(string workingDirectory, CancellationToken ct)
    {
        IReadOnlyList<SpellMetadata> metadata = await SpellScanner.ScanMetadataAsync(
            workingDirectory, ct, GetMaxSpellFileSizeBytes()).ConfigureAwait(false);

        var exports = new List<(string Name, SpellExportDto? Export)>();

        foreach (SpellMetadata item in metadata)
        {
            if (IsUnderGlobalSpellsDirectory(item.FilePath))
            {
                continue;
            }

            ParsedSpell? parsed = await SpellScanner.LoadFullAsync(
                item, workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

            SpellExportDto? exported = parsed is null
                ? null
                : await ExportDetailAsync(ToDetail(parsed, workingDirectory), workingDirectory, ct).ConfigureAwait(false);

            exports.Add((item.Name, exported));
        }

        return exports;
    }

    public async Task<SpellExportDto?> ExportAsync(string name, string? workingDirectory, CancellationToken ct)
    {
        SpellDetail? detail = await GetAsync(name, workingDirectory, ct).ConfigureAwait(false);

        return await ExportDetailAsync(detail, workingDirectory, ct).ConfigureAwait(false);
    }

    private async Task<SpellExportDto?> ExportDetailAsync(SpellDetail? detail, string? workingDirectory, CancellationToken ct)
    {
        if (detail is null || detail.FilePath is null)
        {
            return null;
        }

        string name = detail.Name;

        string? dir = Path.GetDirectoryName(detail.FilePath);

        if (string.IsNullOrEmpty(dir))
        {
            return null;
        }

        long perFileCap = ArcanumSettingClamps.EffectiveSpellMaxFileSizeBytes();

        // Spell export has a code-owned aggregate script-byte envelope. Reuse the clamped workspace
        // read-size cap so a single export cannot stream unbounded content.
        long aggregateScriptCap = ArcanumSettingClamps.MaxFileReadSizeBytes(
            ArcanumRuntimeDefaults.WorkspaceMaxFileReadSizeBytes);

        // Retain one admitted root for the whole bundle. Every read must match its captured
        // identity and still be contained on the opened handle after its bounded read.
        string workspaceRoot = detail.Source == SpellSource.Workspace && !string.IsNullOrWhiteSpace(workingDirectory)
            ? Path.GetFullPath(workingDirectory.Trim())
            : Path.GetFullPath(ArcanumPaths.GlobalSpellsDirectory);

        using SpellReadAuthority? authority = SpellReadAuthority.TryOpen(workspaceRoot);

        if (authority is null)
        {
            return null;
        }

        int maxReadBytes = (int)Math.Min(perFileCap, int.MaxValue - 1);

        string? fullContent = null;

        if (TryGetExportableFileLength(detail.FilePath, workspaceRoot, out _, out FileHandleIdentity specIdentity))
        {
            using FileStream? specStream = authority.OpenFile(detail.FilePath, specIdentity, out _);

            if (specStream is not null)
            {
                SecureUtf8FileReadResult specRead = await SecureFileReader
                    .ReadUtf8TextAsync(specStream, maxReadBytes, ct)
                    .ConfigureAwait(false);

                if (authority.Contains(specStream) && specRead.Status is SecureFileReadStatus.Success)
                {
                    fullContent = specRead.Text;
                }
            }
        }

        if (fullContent is null)
        {
            _logger.LogWarning(
                "Spell {SpellName} export refused: {SpellFile} is not a readable regular file inside its root.",
                name,
                Path.GetFileName(detail.FilePath));

            return null;
        }

        SkillMetadata? metadata = null;

        string? sidecarPath = SkillJsonIO.ResolveSidecarPath(dir);

        if (sidecarPath is not null)
        {
            if (!TryGetExportableFileLength(sidecarPath, workspaceRoot, out long sidecarLength, out FileHandleIdentity sidecarIdentity))
            {
                _logger.LogWarning(
                    "Skipping non-regular {SidecarFile} for spell {SpellName} export.",
                    Path.GetFileName(sidecarPath),
                    name);
            }
            else if (sidecarLength > perFileCap)
            {
                _logger.LogWarning(
                    "Skipping oversized {SidecarFile} for spell {SpellName} export: {Size} bytes exceeds {Cap} bytes.",
                    Path.GetFileName(sidecarPath),
                    name,
                    sidecarLength,
                    perFileCap);
            }
            else
            {
                try
                {
                    using FileStream? sidecarStream = authority.OpenFile(sidecarPath, sidecarIdentity, out _);

                    if (sidecarStream is not null)
                    {
                        SecureUtf8FileReadResult sidecarRead = await SecureFileReader
                            .ReadUtf8TextAsync(sidecarStream, maxReadBytes, ct)
                            .ConfigureAwait(false);

                        if (authority.Contains(sidecarStream) && sidecarRead.Status is SecureFileReadStatus.Success && sidecarRead.Text is not null)
                        {
                            metadata = JsonSerializer.Deserialize(sidecarRead.Text, Core.Serialization.ArcanumCoreJsonContext.Default.SkillMetadata);
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        var scripts = new List<SpellExportScriptDto>();

        // The files a bundle leaves out are named, so a caller can tell a complete bundle from a partial one.
        // The list is bounded like the bundle itself; a spell with a directory full of unusable files still
        // answers with a short list, not an unbounded one, and the count of every omitted file says whether
        // the list is the whole of it.
        var omittedScripts = new List<string>();

        int omittedScriptCount = 0;

        string scriptsDir = Path.Combine(dir, "scripts");

        if (authority.TryReadFileNames(scriptsDir, ct, out string[] scriptNames))
        {
            long totalScriptBytes = 0;

            // The admitted directory enumeration is ordinal and names-only. Keep that order
            // without materializing a second directory-wide array of full paths.
            bool stopped = false;

            foreach (string fileName in scriptNames)
            {
                ct.ThrowIfCancellationRequested();

                string path = Path.Combine(scriptsDir, fileName);

                if (stopped)
                {
                    RecordOmittedScript(omittedScripts, fileName);

                    continue;
                }

                if (scripts.Count >= MaxSpellScriptCount)
                {
                    _logger.LogWarning(
                        "Stopping script export for spell {SpellName}: a bundle carries at most {Cap} scripts.",
                        name,
                        MaxSpellScriptCount);

                    stopped = true;

                    RecordOmittedScript(omittedScripts, fileName);

                    continue;
                }

                if (!TryGetExportableFileLength(path, workspaceRoot, out long fileLength, out FileHandleIdentity scriptIdentity))
                {
                    _logger.LogWarning(
                        "Skipping non-regular script {ScriptPath} for spell {SpellName} export.",
                        path,
                        name);

                    RecordOmittedScript(omittedScripts, fileName);

                    continue;
                }

                if (fileLength > perFileCap)
                {
                    _logger.LogWarning(
                        "Skipping oversized script {ScriptPath} for spell {SpellName} export: {Size} bytes exceeds {Cap} bytes.",
                        path,
                        name,
                        fileLength,
                        perFileCap);

                    RecordOmittedScript(omittedScripts, fileName);

                    continue;
                }

                if (totalScriptBytes + fileLength > aggregateScriptCap)
                {
                    _logger.LogWarning(
                        "Stopping script export for spell {SpellName}: aggregate {Total} bytes + {Size} bytes would exceed cap {Cap} bytes.",
                        name,
                        totalScriptBytes,
                        fileLength,
                        aggregateScriptCap);

                    stopped = true;

                    RecordOmittedScript(omittedScripts, fileName);

                    continue;
                }

                // Scripts are binary, so the bytes go out as read from the admitted handle.
                using FileStream? scriptStream = authority.OpenFile(path, scriptIdentity, out _);

                if (scriptStream is null)
                {
                    RecordOmittedScript(omittedScripts, fileName);

                    continue;
                }

                using SecureFileReadResult scriptRead = await SecureFileReader
                    .ReadBytesAsync(scriptStream, maxReadBytes, ct)
                    .ConfigureAwait(false);

                if (!authority.Contains(scriptStream) || scriptRead.Status is not SecureFileReadStatus.Success)
                {
                    _logger.LogWarning(
                        "Skipping script {ScriptPath} for spell {SpellName} export: the secure read reported {Status}.",
                        path,
                        name,
                        scriptRead.Status);

                    RecordOmittedScript(omittedScripts, fileName);

                    continue;
                }

                scripts.Add(new SpellExportScriptDto(fileName, Convert.ToBase64String(scriptRead.Bytes.Span)));

                totalScriptBytes += scriptRead.Bytes.Length;
            }

            // Every listed file is either carried or recorded as omitted, so the rest are the omitted ones,
            // however many of them the bounded list names.
            omittedScriptCount = scriptNames.Length - scripts.Count;
        }

        return new SpellExportDto(metadata, fullContent, scripts, omittedScripts, omittedScriptCount);
    }

    private static void RecordOmittedScript(List<string> omittedScripts, string fileName)
    {
        if (omittedScripts.Count < MaxSpellScriptCount)
        {
            omittedScripts.Add(fileName);
        }
    }

    public async Task<IReadOnlyList<Result<SpellSummary>>> ImportBatchAsync(
        string workingDirectory, IReadOnlyList<SpellImportRequest> requests, CancellationToken ct)
    {
        if (requests.Count == 0)
        {
            return [];
        }

        string workspaceRoot = workingDirectory.Trim();

        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<SpellMetadata> metadata = await SpellScanner.ScanMetadataAsync(
            workspaceRoot, ct, GetMaxSpellFileSizeBytes()).ConfigureAwait(false);

        var names = metadata.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);

        var results = new List<Result<SpellSummary>>(requests.Count);

        foreach (SpellImportRequest request in requests)
        {
            Result<SpellSummary> result = await ImportCoreAsync(request with { Workspace = workspaceRoot }, ct, names).ConfigureAwait(false);

            results.Add(result);

            if (result.IsSuccess)
            {
                ct = CancellationToken.None;
            }
        }

        return results;
    }

    public Task<Result<SpellSummary>> ImportAsync(SpellImportRequest request, CancellationToken ct) =>
        ImportCoreAsync(request, ct, null);

    private async Task<Result<SpellSummary>> ImportCoreAsync(
        SpellImportRequest request, CancellationToken ct, Dictionary<string, SpellMetadata>? names)
    {
        string? workspace = request.Workspace;

        if (string.IsNullOrWhiteSpace(workspace))
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to import spells."));
        }

        // SpellImportRequest.Payload is a non-required positional parameter, so a body that omits
        // "payload" deserializes it as null. Refuse it as an invalid body rather than letting the
        // dereference below escape the Result flow as an unhandled 500.
        if (request.Payload is null)
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Validation.InvalidBody, "An import payload is required."));
        }

        // The bundle is bounded by the same envelope export emits (per-file and aggregate bytes, and the script
        // count) before anything is parsed, decoded into a staging directory, or scanned for.
        Result<IReadOnlyList<ImportedScript>> bundle = ReadImportBundle(request.Payload);

        if (bundle.IsFailure)
        {
            return Result<SpellSummary>.Failure(bundle.Error);
        }

        // FullContent is the whole SPELL.md an export read, frontmatter included, so it is parsed back into its
        // fields and body here. Writing it as the new spell's body would nest the old frontmatter inside the
        // prompt and drop the system prompt, template, tools and required MCP servers it declares. The sidecar,
        // when the bundle carries one, still wins for the fields it holds.
        SkillMetadata? metadata = request.Payload.Metadata;

        SpellParseResult parsed = SpellFileParser.Parse(request.Payload.FullContent, "imported");

        string name = metadata?.Name ?? parsed.Name;

        CreateSpellRequest create = new(
            name,
            metadata?.Description ?? (parsed.Description.Length == 0 ? null : parsed.Description),
            metadata?.Tags is { Count: > 0 } metadataTags ? metadataTags.ToArray() : parsed.Tags,
            parsed.SystemPrompt,
            parsed.Template,
            metadata?.Model ?? parsed.Model,
            metadata?.Provider ?? parsed.Provider,
            parsed.Tools,
            parsed.RequiredMcpServers,
            Body: parsed.Body,
            Version: metadata?.Version,
            InputSchema: metadata?.InputSchema,
            OutputSchema: metadata?.OutputSchema,
            DeclaredTools: metadata?.DeclaredTools.ToArray(),
            Dependencies: metadata?.Dependencies.ToArray(),
            DefaultParameters: metadata?.DefaultParameters);

        return await ImportCreateStagedAsync(workspace, create, bundle.Value, ct, names).ConfigureAwait(false);
    }

    /// <summary>
    /// A decoded script from an import bundle, held as raw bytes so it reaches disk exactly as exported.
    /// </summary>
    private readonly record struct ImportedScript(string FileName, byte[] Bytes);

    /// <summary>
    /// Checks the import payload against the limits export honours and decodes its scripts, so a bundle that
    /// export could not have produced is refused as <see cref="ErrorCodes.Validation.InvalidBody"/> before any
    /// staging directory exists. A script whose content is not base64 is the same refusal rather than a
    /// <see cref="FormatException"/> that would surface as a write failure.
    /// </summary>
    private static Result<IReadOnlyList<ImportedScript>> ReadImportBundle(SpellExportDto payload)
    {
        long perFileCap = ArcanumSettingClamps.EffectiveSpellMaxFileSizeBytes();

        long aggregateScriptCap = ArcanumSettingClamps.MaxFileReadSizeBytes(
            ArcanumRuntimeDefaults.WorkspaceMaxFileReadSizeBytes);

        if (payload.FullContent is not null && System.Text.Encoding.UTF8.GetByteCount(payload.FullContent) > perFileCap)
        {
            return Result<IReadOnlyList<ImportedScript>>.Failure(
                new Error(ErrorCodes.Validation.InvalidBody, $"The spell file exceeds the {perFileCap} byte limit."));
        }

        IReadOnlyList<SpellExportScriptDto> scripts = payload.Scripts ?? [];

        if (scripts.Count > MaxSpellScriptCount)
        {
            return Result<IReadOnlyList<ImportedScript>>.Failure(
                new Error(ErrorCodes.Validation.InvalidBody, $"A spell bundle carries at most {MaxSpellScriptCount} scripts."));
        }

        List<ImportedScript> decoded = new(scripts.Count);

        long totalBytes = 0;

        foreach (SpellExportScriptDto script in scripts)
        {
            if (script?.FileName is null || script.Base64Content is null)
            {
                return Result<IReadOnlyList<ImportedScript>>.Failure(
                    new Error(ErrorCodes.Validation.InvalidBody, "Every script needs a file name and its base64 content."));
            }

            // Base64 spends four characters on three bytes, so a string this long cannot decode to a script
            // within the per-file limit even allowing for line breaks; refusing it spares the allocation.
            if (script.Base64Content.Length > perFileCap * 2)
            {
                return Result<IReadOnlyList<ImportedScript>>.Failure(
                    new Error(ErrorCodes.Validation.InvalidBody, $"A script exceeds the {perFileCap} byte limit."));
            }

            byte[] bytes;

            try
            {
                bytes = Convert.FromBase64String(script.Base64Content);
            }
            catch (FormatException)
            {
                return Result<IReadOnlyList<ImportedScript>>.Failure(
                    new Error(ErrorCodes.Validation.InvalidBody, "A script's content is not valid base64."));
            }

            if (bytes.Length > perFileCap)
            {
                return Result<IReadOnlyList<ImportedScript>>.Failure(
                    new Error(ErrorCodes.Validation.InvalidBody, $"A script exceeds the {perFileCap} byte limit."));
            }

            totalBytes += bytes.Length;

            if (totalBytes > aggregateScriptCap)
            {
                return Result<IReadOnlyList<ImportedScript>>.Failure(
                    new Error(ErrorCodes.Validation.InvalidBody, $"The scripts together exceed the {aggregateScriptCap} byte limit."));
            }

            decoded.Add(new ImportedScript(script.FileName, bytes));
        }

        return Result<IReadOnlyList<ImportedScript>>.Success(decoded);
    }

    public async Task<Result<SpellSummary>> CloneAsync(string name, string? workingDirectory, CloneSpellRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to clone spells."));
        }

        string? newNameError = ValidateName(request.NewName);

        if (newNameError is not null)
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Spell.InvalidName, newNameError));
        }

        string trimmedNewName = request.NewName.Trim();

        string workspaceRoot = workingDirectory.Trim();

        string spellsRoot = Path.Combine(workspaceRoot, "spells");

        string spellDir = Path.Combine(spellsRoot, trimmedNewName);

        if (IsUnderGlobalSpellsDirectory(spellDir))
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Spell.BuiltinReadOnly, "Cannot clone into the built-in spells directory."));
        }

        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        ParsedSpell? source = FindByName(allSpells, name.Trim());

        if (source is null)
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Spell.NotFound, "No spell exists with that name in the resolved workspace."));
        }

        if (FindByName(allSpells, trimmedNewName) is not null)
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Spell.NameCollision, $"Spell \"{trimmedNewName}\" already exists in this workspace."));
        }

        string content = SpellFileParser.FormatRenamed(source, trimmedNewName);

        WorkspaceMutationPlan physicalPlan = PrepareSpellCreation(workspaceRoot, spellsRoot, spellDir);

        Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

        if (physicalAdmission.IsFailure)
        {
            return physicalAdmission.Error;
        }

        await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

        using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

        try
        {
            using SpellDirectory parent = SpellDirectory.Open(workspaceRoot, spellsRoot, create: true);

            using SpellDirectory staging = parent.CreateStaging();

            BeforeFirstSpellWriteForTests?.Invoke();

            await staging.WriteTextAsync("SPELL.md", content, ct).ConfigureAwait(false);

            if (source.SkillMetadata is not null)
            {
                SkillMetadata clonedMetadata = source.SkillMetadata with { Name = trimmedNewName, ActiveVersion = null };

                await SkillJsonIO.WriteAsync(staging, clonedMetadata, ct).ConfigureAwait(false);
            }

            if (Directory.Exists(spellDir))
            {
                return Result<SpellSummary>.Failure(
                    new Error(ErrorCodes.Spell.NameCollision, $"Spell \"{trimmedNewName}\" already exists in this workspace."));
            }

            staging.Publish(Path.GetFileName(spellDir));

            AfterSpellDirectoryPublishedForTests?.Invoke();

            return Result<SpellSummary>.Success(
                await ReadPublishedSummaryAsync(workspaceRoot, trimmedNewName, content).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to clone spell {SourceName} to {NewName} in {Workspace}", name, trimmedNewName, workspaceRoot);

            return Result<SpellSummary>.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
    }

    public async Task<Result<SpellVersionDto>> CreateVersionAsync(string name, string? workingDirectory, CreateSpellVersionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to create spell versions."));
        }

        if (!SpellVersionPathPolicy.IsValidLabel(request.Version))
        {
            return Result<SpellVersionDto>.Failure(
                new Error(ErrorCodes.Spell.InvalidVersion, $"Invalid version label \"{request.Version}\" \u2014 alphanumeric and dots only."));
        }

        string label = request.Version.Trim();

        string workspaceRoot = workingDirectory.Trim();

        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        string trimmedName = name.Trim();

        ParsedSpell? workspaceSpell = FindWorkspaceSpell(allSpells, trimmedName, workingDirectory);

        if (workspaceSpell is null)
        {
            if (FindBuiltinByName(allSpells, trimmedName) is not null)
            {
                return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.BuiltinReadOnly, "Built-in spells cannot have versions written."));
            }

            return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string versionPath = Path.Combine(workspaceSpell.DirectoryPath, SpellVersionPathPolicy.BuildVersionFileName(label));

        WorkspaceMutationPlan physicalPlan = PrepareSpellFiles(workspaceRoot, workspaceSpell.DirectoryPath, [versionPath]);

        Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

        if (physicalAdmission.IsFailure)
        {
            return physicalAdmission.Error;
        }

        await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

        using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

        try
        {
            using SpellDirectory directory = SpellDirectory.Open(workspaceRoot, workspaceSpell.DirectoryPath);

            if (File.Exists(versionPath))
            {
                return Result<SpellVersionDto>.Failure(
                    new Error(ErrorCodes.Spell.DuplicateVersion, $"Version \"{label}\" already exists for spell \"{trimmedName}\"."));
            }

            string content = SpellFileParser.FormatWithBody(workspaceSpell, request.Body);

            BeforeFirstSpellWriteForTests?.Invoke();

            await directory.WriteTextAsync(Path.GetFileName(versionPath), content, ct).ConfigureAwait(false);

            DateTimeOffset createdAt = File.GetLastWriteTimeUtc(versionPath);

            return Result<SpellVersionDto>.Success(new SpellVersionDto(label, false, createdAt, workspaceSpell.Description));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create version {Version} for spell {SpellName} at {VersionPath}", label, trimmedName, versionPath);

            return Result<SpellVersionDto>.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
    }

    public async Task<Result<SpellVersionDto>> UpdateVersionAsync(string name, string version, string? workingDirectory, UpdateSpellVersionRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to update spell versions."));
        }

        if (!SpellVersionPathPolicy.IsValidLabel(version))
        {
            return Result<SpellVersionDto>.Failure(
                new Error(ErrorCodes.Spell.InvalidVersion, $"Invalid version label \"{version}\" \u2014 alphanumeric and dots only."));
        }

        string label = version.Trim();

        string workspaceRoot = workingDirectory.Trim();

        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        string trimmedName = name.Trim();

        ParsedSpell? workspaceSpell = FindWorkspaceSpell(allSpells, trimmedName, workingDirectory);

        if (workspaceSpell is null)
        {
            if (FindBuiltinByName(allSpells, trimmedName) is not null)
            {
                return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.BuiltinReadOnly, "Built-in spells cannot have versions written."));
            }

            return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string versionPath = Path.Combine(workspaceSpell.DirectoryPath, SpellVersionPathPolicy.BuildVersionFileName(label));

        WorkspaceMutationPlan physicalPlan = PrepareSpellFiles(workspaceRoot, workspaceSpell.DirectoryPath, [versionPath]);

        Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

        if (physicalAdmission.IsFailure)
        {
            return physicalAdmission.Error;
        }

        await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

        using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

        try
        {
            using SpellDirectory directory = SpellDirectory.Open(workspaceRoot, workspaceSpell.DirectoryPath);

            if (!File.Exists(versionPath))
            {
                return Result<SpellVersionDto>.Failure(
                    new Error(ErrorCodes.Spell.NotFound, $"Version \"{label}\" does not exist for spell \"{trimmedName}\"."));
            }

            string content = SpellFileParser.FormatWithBody(workspaceSpell, request.Body);

            BeforeFirstSpellWriteForTests?.Invoke();

            await directory.WriteTextAsync(Path.GetFileName(versionPath), content, ct).ConfigureAwait(false);

            DateTimeOffset createdAt = File.GetLastWriteTimeUtc(versionPath);

            return Result<SpellVersionDto>.Success(new SpellVersionDto(label, false, createdAt, workspaceSpell.Description));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update version {Version} for spell {SpellName} at {VersionPath}", label, trimmedName, versionPath);

            return Result<SpellVersionDto>.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
    }

    public async Task<Result<SpellVersionDetailDto>> GetVersionDetailAsync(string name, string version, string? workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return Result<SpellVersionDetailDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string label = version.Trim();

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        string trimmedName = name.Trim();

        ParsedSpell? spell = FindByName(allSpells, trimmedName);

        if (spell is null)
        {
            return Result<SpellVersionDetailDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string? spellDir = string.IsNullOrWhiteSpace(spell.FilePath)
            ? null
            : Path.GetDirectoryName(spell.FilePath);

        if (string.IsNullOrWhiteSpace(spellDir) || !Directory.Exists(spellDir))
        {
            return Result<SpellVersionDetailDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "The spell directory does not exist."));
        }

        string? activeVersionLabel = spell.SkillMetadata?.ActiveVersion;

        string filePath;

        bool isActive;

        string responseVersion;

        if (string.Equals(label, "(active)", StringComparison.Ordinal))
        {
            filePath = Path.Combine(spellDir, "SPELL.md");

            isActive = true;

            responseVersion = activeVersionLabel ?? "(active)";
        }
        else if (!SpellVersionPathPolicy.IsValidLabel(label))
        {
            return Result<SpellVersionDetailDto>.Failure(
                new Error(ErrorCodes.Spell.InvalidVersion, $"Invalid version label \"{label}\" \u2014 alphanumeric and dots only."));
        }
        else
        {
            filePath = Path.Combine(spellDir, SpellVersionPathPolicy.BuildVersionFileName(label));

            if (!File.Exists(filePath))
            {
                return Result<SpellVersionDetailDto>.Failure(
                    new Error(ErrorCodes.Spell.NotFound, $"Version \"{label}\" does not exist for spell \"{trimmedName}\"."));
            }

            isActive = false;

            responseVersion = label;
        }

        if (!File.Exists(filePath))
        {
            return Result<SpellVersionDetailDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "The active spell file does not exist."));
        }

        ParsedSpell? parsed = await SpellScanner.LoadFullAsync(filePath, workingDirectory, ct, GetMaxSpellFileSizeBytes()).ConfigureAwait(false);

        if (parsed is null)
        {
            return Result<SpellVersionDetailDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "The spell version file could not be read."));
        }

        DateTimeOffset createdAt;

        try
        {
            createdAt = File.GetLastWriteTimeUtc(filePath);
        }
        catch (IOException)
        {
            createdAt = DateTimeOffset.UtcNow;
        }
        catch (UnauthorizedAccessException)
        {
            createdAt = DateTimeOffset.UtcNow;
        }

        string? description = string.IsNullOrWhiteSpace(parsed.Description) ? null : parsed.Description;

        return Result<SpellVersionDetailDto>.Success(
            new SpellVersionDetailDto(responseVersion, isActive, createdAt, description, parsed.Body));
    }

    public async Task<Result<SpellVersionDto>> ActivateVersionAsync(string name, string version, string? workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.NoWorkspace, "A workspace directory is required to activate spell versions."));
        }

        if (!SpellVersionPathPolicy.IsValidLabel(version))
        {
            return Result<SpellVersionDto>.Failure(
                new Error(ErrorCodes.Spell.InvalidVersion, $"Invalid version label \"{version}\" \u2014 alphanumeric and dots only."));
        }

        string label = version.Trim();

        string workspaceRoot = workingDirectory.Trim();

        using IDisposable writeLockReleaser = await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false);

        using MetadataMutation mutation = new(workspaceRoot);

        IReadOnlyList<ParsedSpell> allSpells = await SpellScanner.ScanAsync(workingDirectory, ct, GetMaxSpellFileSizeBytes(), GetMaxSpellDeclaredTools()).ConfigureAwait(false);

        string trimmedName = name.Trim();

        ParsedSpell? workspaceSpell = FindWorkspaceSpell(allSpells, trimmedName, workingDirectory);

        if (workspaceSpell is null)
        {
            if (FindBuiltinByName(allSpells, trimmedName) is not null)
            {
                return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.BuiltinReadOnly, "Built-in spells cannot have versions activated."));
            }

            return Result<SpellVersionDto>.Failure(new Error(ErrorCodes.Spell.NotFound, "Spell was not found."));
        }

        string versionPath = Path.Combine(workspaceSpell.DirectoryPath, SpellVersionPathPolicy.BuildVersionFileName(label));

        string? recordedActiveVersion = workspaceSpell.SkillMetadata?.ActiveVersion;

        string previousLabel = recordedActiveVersion
            ?? (File.Exists(Path.Combine(workspaceSpell.DirectoryPath, SpellVersionPathPolicy.BuildVersionFileName("0")))
                ? DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)
                : "0");

        string previousBackupPath = Path.Combine(workspaceSpell.DirectoryPath, SpellVersionPathPolicy.BuildVersionFileName(previousLabel));

        // Re-activating the already-active label aliases the backup path onto the requested
        // version file. Writing the backup first would replace the archived snapshot with the
        // (possibly drifted) working copy and destroy it irrecoverably, so skip the backup and
        // report no previous label — the version -> SPELL.md copy still runs, because
        // `spell version update` deliberately leaves activeVersion pointing at an edited label.
        bool backupAliasesRequestedVersion = PathsReferToSameFile(previousBackupPath, versionPath);

        WorkspaceMutationPlan physicalPlan = PrepareSpellFiles(workspaceRoot, workspaceSpell.DirectoryPath,
            backupAliasesRequestedVersion
                ? [workspaceSpell.FilePath, Path.Combine(workspaceSpell.DirectoryPath, SkillJsonIO.CanonicalFileName)]
                : [workspaceSpell.FilePath, Path.Combine(workspaceSpell.DirectoryPath, SkillJsonIO.CanonicalFileName), previousBackupPath]);

        Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

        if (physicalAdmission.IsFailure)
        {
            return physicalAdmission.Error;
        }

        await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

        using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

        // What a failure part-way through has to undo: the prior-content backup this call created (one that
        // already existed is the archived snapshot of that label and is never removed) and SPELL.md once it holds
        // the activated version.
        string? createdBackupPath = null;

        bool specReplaced = false;

        SpellDirectory? directory = null;

        try
        {
            directory = SpellDirectory.Open(workspaceRoot, workspaceSpell.DirectoryPath);
            if (!File.Exists(versionPath))
            {
                return Result<SpellVersionDto>.Failure(
                    new Error(ErrorCodes.Spell.NotFound, $"Version \"{label}\" does not exist for spell \"{trimmedName}\"."));
            }

            // The version file is read first, through the scanner's hardened path, so a version that is a FIFO or
            // a link out of the workspace fails before the backup is written rather than leaving it half done.
            long maxSpellFileBytes = GetMaxSpellFileSizeBytes();

            string? newActiveContent = null;

            string refusal = "is not inside the workspace";

            if (WorkspacePathPolicy.RevalidatePathBeforeIo(Path.GetFullPath(workspaceRoot), versionPath))
            {
                using SpellReadAuthority? authority = SpellReadAuthority.TryOpen(workspaceRoot);

                using FileStream? versionStream = authority?.OpenFile(versionPath, null, out _);

                SecureUtf8FileReadResult versionRead = versionStream is null
                    ? new SecureUtf8FileReadResult(SecureFileReadStatus.Rejected, null, 0, default)
                    : await SecureFileReader.ReadUtf8TextAsync(versionStream, (int)Math.Min(maxSpellFileBytes, int.MaxValue - 1), ct).ConfigureAwait(false);

                if (versionStream is not null && authority!.Contains(versionStream) && versionRead.Status is SecureFileReadStatus.Success)
                {
                    newActiveContent = versionRead.Text;
                }
                else
                {
                    refusal = DescribeVersionFileRefusal(versionRead.Status, maxSpellFileBytes);
                }
            }

            if (newActiveContent is null)
            {
                return Result<SpellVersionDto>.Failure(
                    new Error(ErrorCodes.Spell.NotFound, $"Version \"{label}\" of spell \"{trimmedName}\" {refusal}."));
            }

            if (!backupAliasesRequestedVersion)
            {
                bool backupExisted = File.Exists(previousBackupPath);

                await directory.WriteTextAsync(Path.GetFileName(previousBackupPath), workspaceSpell.FullContent, ct).ConfigureAwait(false);

                createdBackupPath = backupExisted ? null : previousBackupPath;
            }

            await directory.WriteTextAsync(Path.GetFileName(workspaceSpell.FilePath), newActiveContent, ct).ConfigureAwait(false);

            specReplaced = true;

            SkillMetadata updatedMetadata = SkillJsonIO.SetActiveVersion(workspaceSpell, label);

            // SPELL.md now holds the activated version, so the sidecar that records which one is active is
            // finished whatever the caller does now: a cancellation between the two files would leave a spell
            // whose active content and recorded active version disagree.
            await SkillJsonIO.WriteAsync(directory, updatedMetadata, CancellationToken.None).ConfigureAwait(false);

            DateTimeOffset activatedAt = File.GetLastWriteTimeUtc(workspaceSpell.FilePath);

            return Result<SpellVersionDto>.Success(
                new SpellVersionDto(label, true, activatedAt, workspaceSpell.Description, backupAliasesRequestedVersion ? null : previousLabel));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteCreatedBackup(directory, createdBackupPath);

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to activate version {Version} for spell {SpellName} at {VersionPath}", label, trimmedName, versionPath);

            // The caller is being told the activation did not happen: SPELL.md goes back to the working copy it
            // held, and the backup this call wrote of it is dropped so it cannot block a later activation.
            if (specReplaced)
            {
                await RestoreSpellFileAsync(directory!, Path.GetFileName(workspaceSpell.FilePath), workspaceSpell.FullContent).ConfigureAwait(false);
            }

            TryDeleteCreatedBackup(directory, createdBackupPath);

            return Result<SpellVersionDto>.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
        finally
        {
            directory?.Dispose();
        }
    }

    /// <summary>
    /// Puts a spell file back to the content it held before an update or activation replaced it, after the
    /// sidecar write that completes the change failed. This is compensating work for a replace that already
    /// happened, so it does not run on the caller's token; if it cannot finish either, the spell is left holding
    /// the new content and the log says so.
    /// </summary>
    private async Task RestoreSpellFileAsync(SpellDirectory directory, string spellFileName, string originalContent)
    {
        using IDisposable rollback = WorkspaceMutationPlan.BeginRollback();

        try
        {
            await directory.RestoreWrittenTextAsync(spellFileName, originalContent, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            WorkspaceMutationPlan.RetainRecovery("rollback_incomplete");

            _logger.LogError(
                ex,
                "Could not restore {SpellPath} after a failed spell write; it is left holding the new content while its sidecar still describes the old.",
                Path.Combine(directory.Path, spellFileName));
        }
    }

    private void TryDeleteCreatedBackup(SpellDirectory? directory, string? backupPath)
    {
        using IDisposable rollback = WorkspaceMutationPlan.BeginRollback();

        if (backupPath is null)
        {
            return;
        }

        try
        {
            if (directory is null || !directory.DeleteFile(Path.GetFileName(backupPath)))
            {
                WorkspaceMutationPlan.RetainRecovery("cleanup_incomplete");
            }
        }
        catch (Exception ex)
        {
            WorkspaceMutationPlan.RetainRecovery("cleanup_incomplete");

            _logger.LogWarning(ex, "Could not remove the backup {BackupPath} a failed version activation wrote.", backupPath);
        }
    }

    /// <summary>
    /// Says why a version file could not be read for activation, so an oversize or non-UTF-8 file is not
    /// reported as though it were a link or a FIFO. The spell scanner applies the same limits, so a file these
    /// refuse is one the catalog could not load back after it had been activated.
    /// </summary>
    private static string DescribeVersionFileRefusal(SecureFileReadStatus status, long maxSpellFileBytes) =>
        status switch
        {
            SecureFileReadStatus.TooLarge => $"is larger than the {maxSpellFileBytes}-byte spell file limit",
            SecureFileReadStatus.InvalidUtf8 => "is not valid UTF-8 text",
            SecureFileReadStatus.NotFound => "does not exist",
            SecureFileReadStatus.Rejected => "is not a regular file inside the spell directory (a symbolic link, a hard-linked file, a FIFO or a device is refused)",
            _ => "could not be read",
        };

    /// <summary>
    /// Compares two spell file paths for filesystem identity. Version labels permit
    /// <c>[A-Za-z0-9.]</c>, so "1.0a" and "1.0A" name the same file on the case-insensitive
    /// defaults of macOS and Windows even though the raw labels differ ordinally.
    /// </summary>
    private static bool PathsReferToSameFile(string left, string right)
    {
        string fullLeft;

        string fullRight;

        try
        {
            fullLeft = Path.GetFullPath(left);

            fullRight = Path.GetFullPath(right);
        }
        catch (Exception)
        {
            return string.Equals(left, right, StringComparison.Ordinal);
        }

        StringComparison cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return fullLeft.Equals(fullRight, cmp);
    }

    private static bool IsUnderGlobalSpellsDirectory(string candidateDir)
    {
        string globalRoot;

        try
        {
            globalRoot = Path.GetFullPath(ArcanumPaths.GlobalSpellsDirectory);
        }
        catch (Exception)
        {
            return false;
        }

        string fullCandidate;

        try
        {
            fullCandidate = Path.GetFullPath(candidateDir);
        }
        catch (Exception)
        {
            return false;
        }

        char sep = Path.DirectorySeparatorChar;

        string prefix = globalRoot.TrimEnd(sep) + sep;

        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return fullCandidate.Equals(globalRoot, cmp) || fullCandidate.StartsWith(prefix, cmp);
    }

    private async Task<Result<SpellSummary>> ImportCreateStagedAsync(
        string workspace,
        CreateSpellRequest create,
        IReadOnlyList<ImportedScript> scripts,
        CancellationToken ct,
        Dictionary<string, SpellMetadata>? names)
    {
        string trimmedName = create.Name.Trim();

        string? nameError = ValidateName(trimmedName);

        if (nameError is not null)
        {
            return Result<SpellSummary>.Failure(new Error(ErrorCodes.Spell.InvalidName, nameError));
        }

        // Import is the second writer of SPELL.md/SPELL.json and must clear the same gate as
        // CreateAsync. Without it a bundle's description/tags/model/provider reach the formatter
        // with only a Trim(), and an embedded newline becomes an extra frontmatter key — including
        // a second `name:`, which the parser lets win and which then shadows a built-in spell.
        string? frontmatterError = SpellFrontmatterValidator.ValidateCreate(create);

        if (frontmatterError is not null)
        {
            return Result<SpellSummary>.Failure(new Error("Spell.InvalidFrontmatter", frontmatterError));
        }

        int maxDeclaredTools = ArcanumSettingClamps.MaxDeclaredTools(ArcanumRuntimeDefaults.Spells.MaxDeclaredTools);

        string? skillBoundsError = SkillJsonBoundsValidator.ValidateCreate(create, maxDeclaredTools);

        if (skillBoundsError is not null)
        {
            return Result<SpellSummary>.Failure(new Error("Spell.InvalidSkillJson", skillBoundsError));
        }

        string workspaceRoot = workspace.Trim();

        // Name collisions are decided on a snapshot read under the write lock, as create does, and a built-in
        // spell's name is refused the same way: a workspace spell shadows a built-in one of the same name, so
        // importing one would let a bundle replace a built-in spell's behavior.
        using IDisposable? writeLockReleaser = names is null
            ? await _workspaceLocks.AcquireAsync(GetWorkspaceLockKey(workspaceRoot), ct).ConfigureAwait(false)
            : null;

        using MetadataMutation mutation = new(workspaceRoot);

        if (names is null)
        {
            IReadOnlyList<SpellMetadata> metadata = await SpellScanner.ScanMetadataAsync(
                workspace, ct, GetMaxSpellFileSizeBytes()).ConfigureAwait(false);

            names = metadata.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        }

        if (names.TryGetValue(trimmedName, out SpellMetadata? existing))
        {
            return Result<SpellSummary>.Failure(
                new Error(
                    ErrorCodes.Spell.NameCollision,
                    IsUnderGlobalSpellsDirectory(existing.FilePath)
                        ? "A built-in spell with that name already exists."
                        : "A spell with that name already exists in the target workspace."));
        }

        string spellsRoot = Path.Combine(workspaceRoot, "spells");

        string spellDir = Path.Combine(spellsRoot, trimmedName);

        bool hasStructured = SkillJsonIO.HasStructuredFields(create);

        string content;

        if (hasStructured
            && string.IsNullOrWhiteSpace(create.Body)
            && string.IsNullOrWhiteSpace(create.SystemPrompt)
            && string.IsNullOrWhiteSpace(create.Template))
        {
            content = SpellMarkdownGenerator.GenerateFromCreateRequest(trimmedName, create);
        }
        else
        {
            content = SpellFileParser.FormatCreate(trimmedName, create);
        }

        WorkspaceMutationPlan physicalPlan = PrepareSpellCreation(workspaceRoot, spellsRoot, spellDir);

        Result<IWorkspaceMutationLease> physicalAdmission = await physicalPlan.AdmitAsync(ct).ConfigureAwait(false);

        if (physicalAdmission.IsFailure)
        {
            return physicalAdmission.Error;
        }

        await using IWorkspaceMutationLease physicalLease = physicalAdmission.Value;

        using IDisposable physicalBinding = physicalPlan.Enter(physicalLease);

        try
        {
            using SpellDirectory parent = SpellDirectory.Open(workspaceRoot, spellsRoot, create: true);

            using SpellDirectory staging = parent.CreateStaging();

            BeforeFirstSpellWriteForTests?.Invoke();

            await staging.WriteTextAsync("SPELL.md", content, ct).ConfigureAwait(false);

            if (hasStructured)
            {
                SkillMetadata metadata = SkillJsonIO.BuildMetadataFromCreate(trimmedName, create);

                await SkillJsonIO.WriteAsync(staging, metadata, ct).ConfigureAwait(false);
            }

            if (scripts.Count > 0)
            {
                using SpellDirectory scriptsDirectory = staging.CreateChild("scripts");

                string scriptsDir = scriptsDirectory.Path;

                foreach (ImportedScript script in scripts)
                {
                    string safeFileName = Path.GetFileName(script.FileName);

                    if (string.IsNullOrWhiteSpace(safeFileName)
                        || !string.Equals(safeFileName, script.FileName.Trim(), StringComparison.Ordinal))
                    {
                        return Result<SpellSummary>.Failure(
                            new Error("Spell.InvalidScriptPath", "Script file names must be bare file names without path separators."));
                    }

                    string targetPath = Path.GetFullPath(Path.Combine(scriptsDir, safeFileName));

                    if (!targetPath.StartsWith(Path.GetFullPath(scriptsDir) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                        && !string.Equals(targetPath, Path.GetFullPath(scriptsDir), StringComparison.Ordinal))
                    {
                        return Result<SpellSummary>.Failure(
                            new Error("Spell.InvalidScriptPath", "Script path would escape the scripts directory."));
                    }

                    await scriptsDirectory.WriteBytesAsync(safeFileName, script.Bytes, ct).ConfigureAwait(false);
                }
            }

            if (Directory.Exists(spellDir))
            {
                return Result<SpellSummary>.Failure(
                    new Error(ErrorCodes.Spell.NameCollision, "A spell with that name already exists in the target workspace."));
            }

            staging.Publish(Path.GetFileName(spellDir));

            names[trimmedName] = new SpellMetadata(trimmedName, create.Description ?? string.Empty, Path.Combine(spellDir, "SPELL.md"));

            AfterSpellDirectoryPublishedForTests?.Invoke();

            return Result<SpellSummary>.Success(
                await ReadPublishedSummaryAsync(workspaceRoot, trimmedName, content).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to import spell {SpellName} into {Workspace}", trimmedName, workspaceRoot);

            return Result<SpellSummary>.Failure(ex is WorkspaceMutationFenceException fenceFailure ? fenceFailure.Error : new Error("Spell.WriteFailed", WriteFailedMessage));
        }
    }

    /// <summary>
    /// Reads the summary of a spell whose directory has just been moved into place. The spell is on disk by
    /// now, so this does not run on the caller's token: a caller that cancels at this point has still created
    /// the spell and is told so, rather than that the write failed. The read is bounded by a token of its own
    /// instead. A read-back that cannot finish, or that does not list the spell, never turns the write into a
    /// failure: the summary is built from the content that was written, which is what the catalog would have
    /// listed, and the log says the read-back could not confirm it.
    /// </summary>
    private async Task<SpellSummary> ReadPublishedSummaryAsync(string workspaceRoot, string spellName, string writtenContent)
    {
        using CancellationTokenSource bounded = new(PublishedSummaryReadTimeout);

        try
        {
            SpellMetadata? metadata = await SpellScanner.TryParseSpellMetadataAsync(
                Path.Combine(workspaceRoot, "spells", spellName, "SPELL.md"),
                GetMaxSpellFileSizeBytes(), workspaceRoot, bounded.Token).ConfigureAwait(false);

            SpellSummary? listed = metadata is not null && string.Equals(metadata.Name, spellName, StringComparison.OrdinalIgnoreCase)
                ? SpellScanner.MapMetadataToSummary(metadata)
                : null;

            if (listed is not null)
            {
                return listed;
            }

            _logger.LogWarning(
                "Spell {SpellName} was written to {Workspace} but the catalog did not list it afterwards; answering from the written content.",
                spellName,
                workspaceRoot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Spell {SpellName} was written to {Workspace} but its summary could not be read back; answering from the written content.",
                spellName,
                workspaceRoot);
        }

        return SummarizeWrittenContent(writtenContent, spellName);
    }

    /// <summary>
    /// The summary the catalog lists for a spell, derived from the SPELL.md text that was written: the same
    /// frontmatter fields the metadata scan reads, with the spell's own name as the directory fallback.
    /// </summary>
    private static SpellSummary SummarizeWrittenContent(string writtenContent, string spellName)
    {
        SpellParseResult parsed = SpellFileParser.Parse(writtenContent, spellName);

        return new SpellSummary(
            parsed.Name,
            string.IsNullOrEmpty(parsed.Description) ? null : parsed.Description,
            SpellSource.Workspace,
            parsed.Tags,
            DeclaredTools: parsed.Tools is { Length: > 0 } tools ? tools : null);
    }

    private async Task<IReadOnlyList<string>> GetMcpToolNamesAsync(string? workingDirectory, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<Microsoft.Extensions.AI.AITool> tools =
                await _mcpManager.GetAvailableToolsAsync(workingDirectory, ct).ConfigureAwait(false);

            return tools.Select(t => t.Name).ToArray();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not list MCP tools for spell validation.");

            return Array.Empty<string>();
        }
    }

    private static bool IsValidJsonObject(JsonDocument doc) =>
        doc.RootElement.ValueKind == JsonValueKind.Object;

    private static SpellSummary ToSummary(ParsedSpell spell) =>
        MapToSummary(spell, IsBuiltinSpell(spell) ? SpellSource.Builtin : SpellSource.Workspace);

    private static SpellSummary ToSummaryWithValidity(ParsedSpell spell, HashSet<string> catalogNames)
    {
        SpellSummary summary = ToSummary(spell);

        string[]? dependencies = spell.SkillMetadata?.Dependencies?
            .Where(static d => !string.IsNullOrWhiteSpace(d))
            .Select(static d => d.Trim())
            .ToArray();

        if (dependencies is not { Length: > 0 })
        {
            return summary;
        }

        string[] unresolved = dependencies
            .Where(dep => !catalogNames.Contains(dep))
            .ToArray();

        if (unresolved.Length == 0)
        {
            return summary with { IsValid = true };
        }

        return summary with { IsValid = false, UnresolvedDependencies = unresolved };
    }

    internal static SpellSummary MapToSummary(ParsedSpell spell, SpellSource source)
    {
        SkillMetadata? meta = spell.SkillMetadata;

        return new SpellSummary(
            spell.Name,
            string.IsNullOrEmpty(spell.Description) ? null : spell.Description,
            source,
            spell.Tags,
            meta?.Version,
            meta?.InputSchema,
            meta?.OutputSchema,
            meta?.DeclaredTools?.ToArray(),
            meta?.Dependencies?.ToArray());
    }

    private static SpellDetail ToDetail(ParsedSpell spell, string? workingDirectory)
    {
        bool isBuiltin = IsBuiltinSpell(spell);

        SpellSource source = isBuiltin ? SpellSource.Builtin : SpellSource.Workspace;

        SkillMetadata? meta = spell.SkillMetadata;

        return new SpellDetail(
            spell.Name,
            string.IsNullOrEmpty(spell.Description) ? null : spell.Description,
            source,
            spell.Tags,
            spell.SystemPrompt,
            spell.Template,
            string.IsNullOrEmpty(spell.Body) ? null : spell.Body,
            spell.Model,
            spell.Provider,
            spell.Tools,
            spell.RequiredMcpServers,
            isBuiltin ? null : workingDirectory,
            spell.FilePath,
            meta?.Version,
            meta?.InputSchema,
            meta?.OutputSchema,
            meta?.DeclaredTools?.ToArray(),
            meta?.Dependencies?.ToArray(),
            meta?.ActiveVersion);
    }

    internal static bool IsBuiltinSpell(ParsedSpell spell)
    {
        string globalRoot;

        try
        {
            globalRoot = Path.GetFullPath(ArcanumPaths.GlobalSpellsDirectory);
        }
        catch (Exception)
        {
            return false;
        }

        string filePath;

        try
        {
            filePath = Path.GetFullPath(spell.FilePath);
        }
        catch (Exception)
        {
            return false;
        }

        char sep = Path.DirectorySeparatorChar;

        string prefix = globalRoot.TrimEnd(sep) + sep;

        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        return filePath.Equals(globalRoot, cmp) || filePath.StartsWith(prefix, cmp);
    }

    private static ParsedSpell? FindByName(IReadOnlyList<ParsedSpell> spells, string name)
    {
        for (int i = 0; i < spells.Count; i++)
        {
            if (string.Equals(spells[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return spells[i];
            }
        }

        return null;
    }

    private static ParsedSpell? FindBuiltinByName(IReadOnlyList<ParsedSpell> spells, string name)
    {
        for (int i = 0; i < spells.Count; i++)
        {
            ParsedSpell spell = spells[i];

            if (string.Equals(spell.Name, name, StringComparison.OrdinalIgnoreCase) && IsBuiltinSpell(spell))
            {
                return spell;
            }
        }

        return null;
    }

    private static ParsedSpell? FindWorkspaceSpell(IReadOnlyList<ParsedSpell> spells, string name, string workingDirectory)
    {
        for (int i = 0; i < spells.Count; i++)
        {
            ParsedSpell spell = spells[i];

            if (!string.Equals(spell.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!IsBuiltinSpell(spell))
            {
                return spell;
            }
        }

        return null;
    }

    private static string? ValidateName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Spell name is required.";
        }

        string trimmed = name.Trim();

        if (!ValidNameRegex.IsMatch(trimmed))
        {
            return "Spell name must contain only letters, digits, hyphens, and underscores.";
        }

        return null;
    }

    internal static bool TryResolveDeleteTarget(
        string workingDirectory,
        string trimmedName,
        ParsedSpell workspaceSpell,
        out string spellDirectory,
        out Error error)
    {
        spellDirectory = string.Empty;

        error = Error.None;

        string workspaceRoot;

        try
        {
            workspaceRoot = Path.GetFullPath(workingDirectory.Trim());
        }
        catch (Exception)
        {
            error = new Error(ErrorCodes.Spell.InvalidWorkspace, "The workspace directory could not be resolved.");

            return false;
        }

        string candidateDir;

        try
        {
            candidateDir = Path.GetFullPath(workspaceSpell.DirectoryPath);
        }
        catch (Exception)
        {
            error = new Error("Spell.UnsafeDelete", "The spell directory could not be resolved.");

            return false;
        }

        if (WorkspaceRootPolicy.IsSamePath(candidateDir, workspaceRoot))
        {
            error = new Error(
                "Spell.UnsafeDelete",
                "Cannot delete a spell whose directory is the workspace root.");

            return false;
        }

        if (!WorkspaceRootPolicy.IsStrictChildPath(workspaceRoot, candidateDir))
        {
            error = new Error(
                "Spell.UnsafeDelete",
                "The spell directory is outside the workspace root.");

            return false;
        }

        string canonicalDir;

        try
        {
            canonicalDir = Path.GetFullPath(Path.Combine(workspaceRoot, "spells", trimmedName));
        }
        catch (Exception)
        {
            error = new Error("Spell.UnsafeDelete", "The managed spell directory could not be resolved.");

            return false;
        }

        if (WorkspaceRootPolicy.IsSamePath(candidateDir, canonicalDir))
        {
            spellDirectory = candidateDir;

            return true;
        }

        string folderName = Path.GetFileName(
            candidateDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

        if (string.Equals(folderName, trimmedName, StringComparison.OrdinalIgnoreCase))
        {
            spellDirectory = candidateDir;

            return true;
        }

        error = new Error(
            "Spell.UnsafeDelete",
            "Spell can only be deleted from workspace/spells/{name} or a folder matching the spell name.");

        return false;
    }

    private static string GetWorkspaceLockKey(string workspaceRoot)
    {
        string key;

        try
        {
            key = Path.GetFullPath(workspaceRoot.Trim());
        }
        catch (Exception)
        {
            key = workspaceRoot.Trim();
        }

        return key;
    }

    /// <summary>
    /// Stat gate for a file the export is about to read: inside the workspace root when one applies, and an
    /// unaliased regular file. A FIFO or device stats as length 0, so the length alone proves nothing.
    /// </summary>
    private static bool TryGetExportableFileLength(string filePath, string workspaceRoot, out long length, out FileHandleIdentity identity)
    {
        length = 0L;

        identity = default;

        if (!WorkspacePathPolicy.RevalidatePathBeforeIo(workspaceRoot, filePath)
            || !FileHandleIdentityInterop.TryGetPathMetadata(filePath, out FileHandleMetadata metadata)
            || metadata.Kind != FileSystemObjectKind.RegularFile
            || metadata.HardLinkCount != 1)
        {
            return false;
        }

        identity = metadata.Identity;

        try
        {
            length = new FileInfo(filePath).Length;

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex ValidNamePattern();
}
