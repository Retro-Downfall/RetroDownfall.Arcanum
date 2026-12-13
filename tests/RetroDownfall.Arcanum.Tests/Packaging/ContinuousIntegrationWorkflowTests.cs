using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.VisualStudio.TestPlatform.Common.Filtering;

using Xunit;

namespace RetroDownfall.Arcanum.Tests.Packaging;

public sealed class ContinuousIntegrationWorkflowTests
{
    /// <summary>
    /// One job of a workflow under <c>.github/workflows</c>: the runner it asks for, whether a
    /// job-level <c>if:</c> gates it, and every line of its body.
    /// </summary>
    private sealed record WorkflowJob(string Id, string RunsOn, bool IsConditional, string Body);

    // The closed list of source analysis partitions: the CI job that runs each, the name it shows, the worker slots it asks the runner for and
    // the partition it passes. The two production partitions keep two slots (production reserves up to three and the runner gives it the two). A
    // fixture partition asks for one slot and so for one fixture process: the process keeps the bound production compilations in memory, and a
    // standard macos-26 runner has about 7 GB.
    private static readonly (string JobId, string Name, string Partition, int Jobs)[] SourceAnalysisPartitions =
    [
        ("hosted-producer-primary-analysis", "Hosted producer primary analysis", "primary", 2),
        ("hosted-producer-additional-analysis", "Hosted producer additional analysis", "additional", 2),
        ("hosted-producer-fixture-analysis", "Hosted producer fixture analysis", "fixtures", 1),
        ("hosted-producer-fixture-build-analysis", "Hosted producer fixture build analysis", "fixtures-build", 1),
        ("hosted-producer-serve-host-analysis", "Hosted producer serve host analysis", "serve-host", 1),
    ];

    private static WorkflowJob[] SourceAnalysisWorkers(string repositoryRoot) =>
        [.. ContinuousIntegrationJobs(repositoryRoot).Where(static job => job.Id.StartsWith("hosted-producer-", StringComparison.Ordinal) && job.Id != "hosted-producer-analysis")];

    [Fact]
    public void Macos_source_analysis_partitions_each_keep_the_existing_worker_and_deadline_bounds()
    {
        WorkflowJob[] lanes = SourceAnalysisWorkers(FindRepositoryRoot());

        Assert.Equal(
            SourceAnalysisPartitions.Select(static entry => entry.JobId).Order(StringComparer.Ordinal),
            lanes.Select(static lane => lane.Id).Order(StringComparer.Ordinal));

        foreach ((string jobId, string name, string partition, int jobs) in SourceAnalysisPartitions)
        {
            WorkflowJob lane = Assert.Single(lanes, job => job.Id == jobId);

            Assert.Equal("macos-26", lane.RunsOn);

            Assert.True(IsFullQualificationOnly(lane));

            Assert.Contains(ResolvedSdkInput, lane.Body, StringComparison.Ordinal);

            Assert.Contains("--configuration Release", lane.Body, StringComparison.Ordinal);

            Assert.Contains("--jobs " + jobs + " ", lane.Body, StringComparison.Ordinal);

            // The deadline is sized against the macos-26 hosted runner (3 CPUs, about 7 GB), not against the faster machine the lanes were first measured on: the
            // primary lane's one shared discovery took about 22 minutes there. The analysis step may run a minute past the deadline for the runner to report it,
            // and the job covers the checkout and the build before the step.
            Assert.Contains("--timeout-seconds 3540", lane.Body, StringComparison.Ordinal);

            string[] laneLines = lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

            int jobMinutes = Assert.Single(
                laneLines
                    .Where(static line => WorkflowIndentOf(line) == 4 && line.Trim().StartsWith("timeout-minutes:", StringComparison.Ordinal))
                    .Select(static line => int.Parse(line.Trim()["timeout-minutes:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture)));

            int stepMinutes = Assert.Single(
                laneLines
                    .Where(static line => WorkflowIndentOf(line) == 8 && line.Trim().StartsWith("timeout-minutes:", StringComparison.Ordinal))
                    .Select(static line => int.Parse(line.Trim()["timeout-minutes:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture)));

            Assert.Equal(60, stepMinutes);

            Assert.Equal(80, jobMinutes);

            Assert.True(3540 < stepMinutes * 60, "The step must outlast the runner's own deadline so the runner reports it instead of the step being cancelled.");

            Assert.True(stepMinutes < jobMinutes, "The job must cover the checkout and the build as well as the analysis step.");

            Assert.Contains("--source-sha \"$GITHUB_SHA\"", lane.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("continue-on-error:", lane.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("--collect", lane.Body, StringComparison.Ordinal);

            Assert.Contains("name: " + name, lane.Body, StringComparison.Ordinal);

            Assert.Single(Regex.Matches(lane.Body, @"--partition (\S+)"));

            Assert.Contains("--partition " + partition + " ", lane.Body, StringComparison.Ordinal);

            Assert.Contains("name: " + jobId, lane.Body, StringComparison.Ordinal);
        }

        // Each worker uploads evidence under its own name, so no two partitions can overwrite one another's receipt.
        Assert.Equal(
            lanes.Length,
            lanes.Select(static lane => SourceAnalysisArtifactName(lane.Body)).Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Source_analysis_artifact_selection_preserves_the_exact_name_for_each_line_ending(string newline)
    {
        string body = string.Join(newline,
            "      - name: Upload evidence",
            "        uses: actions/upload-artifact@pinned",
            "        with:",
            "          name: hosted-producer-primary-analysis",
            "          path: .tmp/coverage/analysis-primary");

        Assert.Equal("hosted-producer-primary-analysis", SourceAnalysisArtifactName(body));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Source_analysis_dependency_selection_retains_only_worker_job_names_for_each_line_ending(string newline)
    {
        string body = string.Join(newline,
            "    needs:",
            "      - scope",
            "      - build-test",
            "      - hosted-producer-primary-analysis",
            "      - hosted-producer-additional-analysis",
            "    if: always()",
            "    steps:",
            "      - name: Reconcile evidence");

        Assert.Equal(
            new[] { "hosted-producer-primary-analysis", "hosted-producer-additional-analysis" },
            SourceAnalysisDependencies(body));
    }

    private static string SourceAnalysisArtifactName(string body) =>
        Regex.Match(body, @"upload-artifact@[^\n]*\n\s+with:\r?\n\s+name: (\S+)").Groups[1].Value;

    private static string[] SourceAnalysisDependencies(string body) =>
        [.. Regex.Matches(body, @"^      - (hosted-producer-\S+)\r?$", RegexOptions.Multiline).Select(static match => match.Groups[1].Value)];

    [Fact]
    public void A_fixture_partition_is_one_process_on_one_slot_and_never_runs_production()
    {
        foreach ((string jobId, _, string partition, _) in SourceAnalysisPartitions.Where(static entry => entry.Partition is "fixtures" or "fixtures-build" or "serve-host"))
        {
            WorkflowJob lane = Assert.Single(SourceAnalysisWorkers(FindRepositoryRoot()), job => job.Id == jobId);

            Assert.Contains("--jobs 1 ", lane.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("--jobs 2", lane.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("--partition primary", lane.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("--partition additional", lane.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("ARCANUM_HOSTED_ANALYSIS_ROOT_WORKERS", lane.Body, StringComparison.Ordinal);

            Assert.Contains("--partition " + partition + " ", lane.Body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Source_analysis_authority_requires_every_worker_and_reconciles_their_artifacts()
    {
        WorkflowJob lane = Assert.Single(
            ContinuousIntegrationJobs(FindRepositoryRoot()),
            static job => job.Id == "hosted-producer-analysis");

        Assert.Equal("hosted-producer-analysis", lane.Id);

        Assert.Equal("ubuntu-latest", lane.RunsOn);

        Assert.True(lane.IsConditional);

        Assert.Contains("name: Hosted producer source analysis", lane.Body, StringComparison.Ordinal);

        Assert.Contains("if: always()", lane.Body, StringComparison.Ordinal);

        // The authority needs exactly the workers, so a partition added to the list without a worker, or a worker without a partition, fails here.
        string[] needs = SourceAnalysisDependencies(lane.Body);

        Assert.Equal(
            SourceAnalysisPartitions.Select(static entry => entry.JobId).Order(StringComparer.Ordinal),
            needs.Order(StringComparer.Ordinal));

        foreach ((string jobId, _, string partition, _) in SourceAnalysisPartitions)
        {
            Assert.Contains("needs." + jobId + ".result", lane.Body, StringComparison.Ordinal);

            Assert.Contains("name: " + jobId + "\n          path: .tmp/coverage/analysis-" + partition, lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

            Assert.Contains("--aggregate-" + partition + "-results .tmp/coverage/analysis-" + partition, lane.Body, StringComparison.Ordinal);
        }

        Assert.Contains("--source-sha \"$GITHUB_SHA\"", lane.Body, StringComparison.Ordinal);

        Assert.Contains("--aggregate-summary .tmp/coverage/analysis-authority/hosted-producer-analysis-summary.json", lane.Body, StringComparison.Ordinal);

        Assert.Contains("name: hosted-producer-analysis-authority", lane.Body, StringComparison.Ordinal);

        Assert.Contains("if: always()", lane.Body, StringComparison.Ordinal);

        Assert.Contains("uses: actions/upload-artifact@", lane.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Source_analysis_workers_retain_progress_and_receipt_artifacts_even_on_failure()
    {
        WorkflowJob[] lanes = SourceAnalysisWorkers(FindRepositoryRoot());

        Assert.Equal(SourceAnalysisPartitions.Length, lanes.Length);

        foreach (WorkflowJob lane in lanes)
        {
            string[] steps = lane.Body
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split("      - name:", StringSplitOptions.None);

            string analysis = Assert.Single(
                steps,
                static step => step.Contains(
                    "python3 scripts/hosted_producer_analysis_runner.py",
                    StringComparison.Ordinal));

            string artifact = Assert.Single(
                steps,
                static step => step.Contains(
                    "uses: actions/upload-artifact@",
                    StringComparison.Ordinal));

            Assert.Contains("if: always()", artifact, StringComparison.Ordinal);

            Assert.Contains("path: .tmp/coverage/analysis/", artifact, StringComparison.Ordinal);

            Assert.True(Array.IndexOf(steps, artifact) > Array.IndexOf(steps, analysis));
        }
    }

    // The memory the lanes were measured to need (DESIGN, Verification Memory) is the memory of the test host alone, on a runner of about 7 GB. The build
    // that runs right before the analysis leaves the Roslyn compiler server and the MSBuild nodes resident by default, several GB between them on a
    // build of this size, and they are not part of that measurement. Each worker therefore builds without build servers and then shuts down any that
    // exist, before the analysis starts.
    [Fact]
    public void Source_analysis_workers_leave_no_build_server_resident_while_the_analysis_runs()
    {
        WorkflowJob[] lanes = SourceAnalysisWorkers(FindRepositoryRoot());

        Assert.Equal(SourceAnalysisPartitions.Length, lanes.Length);

        foreach (WorkflowJob lane in lanes)
        {
            string[] steps = lane.Body
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Split("      - name:", StringSplitOptions.None);

            string build = Assert.Single(
                steps,
                static step => step.Contains("dotnet build tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj", StringComparison.Ordinal));

            Assert.Contains("--configuration Release", build, StringComparison.Ordinal);

            Assert.Contains("--disable-build-servers", build, StringComparison.Ordinal);

            string shutdown = Assert.Single(
                steps,
                static step => step.Contains("dotnet build-server shutdown", StringComparison.Ordinal));

            string analysis = Assert.Single(
                steps,
                static step => step.Contains("python3 scripts/hosted_producer_analysis_runner.py", StringComparison.Ordinal)
                    && step.Contains("--partition ", StringComparison.Ordinal));

            int buildAt = Array.IndexOf(steps, build);

            int shutdownAt = Array.IndexOf(steps, shutdown);

            int analysisAt = Array.IndexOf(steps, analysis);

            Assert.True(buildAt < shutdownAt, lane.Id + " must shut the build servers down after it builds.");

            Assert.True(shutdownAt < analysisAt, lane.Id + " must shut the build servers down before the analysis starts.");
        }
    }

    [Fact]
    public void Runtime_lanes_delegate_source_analysis_without_weakening_coverage()
    {
        WorkflowJob[] jobs = ContinuousIntegrationJobs(FindRepositoryRoot()).ToArray();

        WorkflowJob coverage = Assert.Single(jobs, static job => job.Id == "build-test");

        Assert.Contains("./scripts/coverage.sh --threshold --ci-runtime-only", coverage.Body, StringComparison.Ordinal);

        foreach (WorkflowJob lane in jobs.Where(static job => job.Id is "build-test" or "windows-suite" or "windows-arm64-suite"))
        {
            Assert.DoesNotContain("python scripts/hosted_producer_analysis_runner.py", lane.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("--feature", lane.Body, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("windows-suite")]
    [InlineData("windows-arm64-suite")]
    public void Windows_runtime_selection_retains_native_security_and_operating_system_contracts(string jobId)
    {
        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), job => job.Id == jobId);

        string command = Assert.Single(lane.Body.Split('\n'), static line => line.Contains("Category!=HostedProducerAnalysis&(", StringComparison.Ordinal));

        string[] classes =
        [
            "Platform.WindowsCiSurfaceTests",
            "NativeSqlCipher.NativeSqlCipherDeliveryTests",
            "NativeSqlCipher.SqlCipherCompatibilityTests",
            "Security.OsCredentialStoreRoundTripTests",
            "Platform.ProcessResourceLimiterWindowsBehaviorTests",
            "Platform.WindowsJobObjectSessionTests",
            "Process.WindowsAppContainerPolicyTests",
            "Process.WindowsAppContainerRestoreJournalTests",
            "Process.WindowsAppContainerBrokerTests",
            "Process.WindowsAppContainerAclTests",
            "Process.WindowsBrokerTargetResolverTests",
            "Process.ChildProcessSandboxRootsTests",
            "Process.WindowsAppContainerJobAssignmentTests",
            "Process.WindowsAppContainerBrokerExitTests",
            "Process.WindowsAppContainerRootLockBudgetTests",
            "Process.ChildProcessBoundaryBehaviorTests",
            "Process.ChildProcessFilesystemJailTests",
            "Process.CappedChildProcessRunnerStandardInputTests",
            "Familiars.FamiliarExecutableResolverTests",
            "Intelligence.Spells.SpellDirectoryTests",
            "Repositories.SpellRepositoryTests",
            "Workspaces.SpellScannerTests",
            "Guild.GuildWorkspaceLeaseHostLockTests",
        ];

        string[] methods =
        [
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_delete_durably_succeeds_after_publication",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_read_fails_closed_when_the_published_file_acl_is_weakened",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_owner_only_application_accepts_an_enumerated_modify_only_read_handle",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_owner_only_application_refuses_a_weakened_same_file_without_changing_its_acl",
            "Cli.FullInstallationResetAttestationFileReaderTests.Reader_rejects_a_file_not_controlled_only_by_the_current_owner",
            "Mcp.WorkspacePathPolicySymlinkTests.IsPathUnderWorkspace_OnWindows_IgnoresDirectoryNameCase",
            "Platform.ProcessResourceLimiterTests.Apply_returns_assign_after_start_on_windows",
            "Security.HttpsCertificateLoaderTests.Load_PemPair_OnWindows_ZeroesTheExportedPkcs12Buffer",
            "Security.SecureFileReaderTests.TryOpenRegularFile_on_windows_rejects_reparse_symlink",
            "Workspaces.PhysicalFileSystemBrowserTests.ListAsync_And_ReadAsync_NormalizeBackslashesInRelativePaths_OnWindows",
            "Diagnostics.MaintenanceLockCheckTests.Windows_read_only_stale_lock_is_degraded_and_its_bytes_are_unchanged",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_compare_unlink_removes_the_name_while_the_retained_evidence_handle_stays_readable",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_real_primitives_reinspect_then_publish_a_new_working_file",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_no_replace_rename_preserves_both_files_when_destination_exists",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_exchange_through_the_real_primitives_retains_authentic_predecessor_identity",
            "Storage.AtomicFileTests.ReplaceAsync_rejects_existing_file_with_multiple_hard_links",
            "Mcp.FileHandleIdentityTests.TryGetPathMetadata_hard_link_reports_multiple_links",
            "Configuration.ConfigurationPresetPersistenceTests.Journal_cleanup_reports_a_denied_delete_instead_of_throwing",
            "Cli.CliOutputFileTests.Replacing_an_existing_file_keeps_its_attributes_on_Windows",
            "Cli.ConfigCommandTests.Cancelling_the_edit_terminates_the_spawned_editor_on_Windows",
            "Data.GrimoireMaintenanceConnectionFactoryTests.OpenJournalCandidateReopenAsync_OpensAWindowsPathContainingSpacePercentHashAndDriveColon",
            "Fixtures.TestDirectoryCleanupTests.TryDelete_reports_a_tree_Windows_cannot_delete_because_a_file_is_still_open",
            "Api.WorkspaceIndexAliasEndpointTests.Indexed_alias_is_visible_without_changing_persisted_identity_or_crossing_workspace_scope",
            "Backup.BackupCreateRecoveryHandlerTests.Windows_a_planned_checkpoint_with_an_empty_directory_readable_by_everyone_is_preserved",
            "Backup.BackupInventoryPlannerTests.Windows_treats_a_trailing_dot_name_as_the_same_destination",
            "Cli.CommandCenter.CommandCenterTurnAttachmentBuilderTests.Windows_a_reparse_point_that_names_no_other_location_stages",
            "Cli.CommandCenter.CommandCenterTurnAttachmentBuilderTests.Windows_a_symbolic_link_to_a_regular_file_stages",
            "Cli.CommandCenter.CommandCenterTurnAttachmentBuilderTests.Windows_an_ordinary_file_stages_by_at_token_and_by_attach",
            "Cli.CommandCenter.CommandCenterTurnAttachmentBuilderTests.Windows_the_open_reads_an_ordinary_file_and_refuses_a_directory",
            "Cli.McpWorkspacePathTests.On_Windows_a_real_path_in_another_case_and_separator_is_the_same_location",
            "Cli.RecentResourceStoreTests.CreateStagingFile_leaves_an_empty_staging_file_owner_only_on_windows",
            "GrimoireTransitions.GrimoireOfflineTransitionJournalFileStoreTests.Windows_exchange_by_no_replace_renames_publishes_through_the_real_primitives",
            "Hosting.DaemonManagerTests.Windows_real_runner_install_reports_a_missing_sc_exe_as_a_start_failure_not_an_elevation_problem",
            "Hosting.DaemonManagerTests.Windows_real_runner_install_without_an_account_refuses_without_starting_sc_exe",
            "Hosting.DaemonManagerTests.Windows_real_runner_reports_a_start_failure_for_a_missing_sc_exe_as_a_fatal_error",
            "Hosting.DaemonManagerTests.Windows_real_sc_exe_answers_a_query_for_a_missing_service_with_1060",
            "Hosting.DaemonProcessRunnerTests.Windows_HungChild_AndItsGrandchild_AreKilledAtTimeout",
            "Hosting.PidFileOwnershipTests.Windows_look_up_answers_for_the_system_process_whether_or_not_it_can_be_opened",
            "Hosting.PidFileServiceTests.Windows_a_claim_over_a_file_with_a_pending_delete_is_retried_not_thrown",
            "Mcp.FileHandleIdentityTests.Windows_handle_identity_is_resolved_from_FileIdInfo",
            "Mcp.WorkspacePathPolicySymlinkTests.IsPathUnderWorkspaceWithSymlinkCheck_OnWindows_RejectsLinkWhoseTextualInterpretationEscapes",
            "Security.DataProtectionSecretStoreTests.Windows_secret_save_leaves_the_directory_and_mirror_owner_only",
            "Security.FileEncryptionRuntimeCompositionTests.Windows_key_ring_directory_is_created_owner_only",
            "Security.GrimoireKdfSidecarTests.Write_preserves_the_original_failure_when_windows_refuses_the_temp_cleanup",
            "Security.HostProcessToolsMarkerNativeCapabilityContractTests.The_windows_arm_opens_compare_deletes_and_proves_the_real_fixed_slot_absent",
            "Security.HttpsCertificateLoaderTests.LoadPem_OnWindows_ProducesSchannelBindableCertificate",
            "Security.HttpsCertificateLoaderTests.LoadPfx_OnWindows_ProducesSchannelBindableCertificate",
            "Security.SecureFilePermissionsTests.CreateOwnerOnlyTempFile_is_owner_only_from_the_create_on_windows",
            "Storage.EncryptedBlobStoreTests.Windows_streaming_writer_replaces_destination_held_open_by_reader",
            "Weave.WorkspaceIndexingServiceTests.Dot_prefixed_entries_that_Windows_does_not_hide_are_still_never_indexed",
            "Workspaces.PhysicalFileSystemWriterTests.Windows_lane_alias_spellings_of_protected_metadata_are_refused_and_plant_nothing",
            "Workspaces.WorkspaceProtectedPathsTests.Windows_lane_stream_suffix_and_numbered_short_name_aliases_are_protected_on_the_host_platform",
            "Workspaces.WorkspaceProtectedPathsTests.Windows_lane_trailing_dot_git_alias_is_protected_on_the_host_platform",
            "Backup.BackupArchiveCodecTests.Windows_verifies_an_encrypted_wal_archive_from_a_safety_backup_depth",
            "Security.IdentityOwnedFileSystemCleanupTests.Windows_cleanup_can_verify_a_quarantined_file_beyond_the_legacy_path_limit",
            "Security.IdentityOwnedFileSystemCleanupTests.Windows_no_follow_metadata_preserves_an_already_extended_nt_path",
        ];

        string expected = string.Join('|', classes.Select(static name => "FullyQualifiedName~RetroDownfall.Arcanum.Tests." + name)
            .Prepend("FullyQualifiedName~AiReflection")
            .Concat(methods.Select(static name => "FullyQualifiedName=RetroDownfall.Arcanum.Tests." + name)));

        Assert.Contains("--filter \"Category!=Perf&Category!=HostedProducerAnalysis&(" + expected + ")\"", command, StringComparison.Ordinal);

        Assert.Contains("ARCANUM_REQUIRE_WINDOWS_SUITE: true", lane.Body, StringComparison.Ordinal);

        Assert.Contains("ARCANUM_TEST_OS_CREDENTIAL_STORE: true", lane.Body, StringComparison.Ordinal);

        Assert.Contains("FullyQualifiedName=RetroDownfall.Compendium.Ux.Tests.Compendium.ConfigurationStoreSmokeTests.WriteAsync_hardens_the_destination_that_arrived_with_loose_permissions", lane.Body, StringComparison.Ordinal);

        // The broker re-executes the already-qualified retained apphost, never a second publish.
        string rid = jobId == "windows-arm64-suite" ? "win-arm64" : "win-x64";

        string[] steps = lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("      - name:", StringSplitOptions.None);

        string shipping = Assert.Single(steps, step => step.Contains(
            "./scripts/verify-shipping-publish.sh --rid " + rid, StringComparison.Ordinal));

        string suite = Assert.Single(steps, static step => step.StartsWith(" Test Arcanum\n", StringComparison.Ordinal));

        Assert.DoesNotContain("dotnet publish src/RetroDownfall.Arcanum.Cli/RetroDownfall.Arcanum.Cli.csproj", lane.Body, StringComparison.Ordinal);

        Assert.Contains("--retain-publish-dir", shipping, StringComparison.Ordinal);

        Assert.Contains("shell: bash", shipping, StringComparison.Ordinal);

        Assert.DoesNotContain("continue-on-error:", shipping, StringComparison.Ordinal);

        Assert.DoesNotContain("if:", shipping, StringComparison.Ordinal);

        Assert.Contains("ARCANUM_PUBLISHED_EXECUTABLE=", shipping, StringComparison.Ordinal);

        Assert.True(Array.IndexOf(steps, shipping) < Array.IndexOf(steps, suite));
    }

    [Theory]
    [InlineData("windows-suite")]
    [InlineData("windows-arm64-suite")]
    public void Windows_runtime_lanes_execute_the_complete_ai_reflection_guard(string jobId)
    {
        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), job => job.Id == jobId);

        string execution = Assert.Single(
            lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split("      - name:", StringSplitOptions.None),
            static step => step.StartsWith(" Test Arcanum\n", StringComparison.Ordinal));

        Assert.DoesNotContain("if:", execution, StringComparison.Ordinal);

        Assert.DoesNotContain("continue-on-error:", execution, StringComparison.Ordinal);

        Assert.Contains("shell: pwsh", execution, StringComparison.Ordinal);

        Assert.Contains("run: |", execution, StringComparison.Ordinal);

        string command = Assert.Single(
            execution.Replace("`\n", " ", StringComparison.Ordinal).Split('\n'),
            static line => line.TrimStart().StartsWith("dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj ", StringComparison.Ordinal));

        Match filterArgument = Assert.Single(Regex.Matches(command, "--filter \"(?<filter>[^\"]+)\""));

        string filter = filterArgument.Groups["filter"].Value;

        FilterExpressionWrapper expression = new(filter);

        Assert.Null(expression.ParseError);

        (string FullName, string[] Categories)[] guard = [.. ArcanumTestMethodCategories()
            .Where(static method => method.FullName.StartsWith("RetroDownfall.Arcanum.Tests.Build.AiReflection", StringComparison.Ordinal))];

        Assert.NotEmpty(guard);

        Assert.All(guard, method => Assert.True(
            expression.Evaluate(property => property switch
            {
                "FullyQualifiedName" => method.FullName,
                "Category" => method.Categories,
                _ => null,
            }),
            $"{jobId}'s Test Arcanum command does not select {method.FullName}."));

        Assert.Contains(TestFilterEntry.Matches(filter), static entry =>
            entry.Groups["operator"].Value == "~" && entry.Groups["name"].Value == "AiReflection");

        Assert.Contains("if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }", execution, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("NativeSqlCipher.NativeSqlCipherWindowsImportTableTests.A_dll_importing_the_visual_cpp_runtime_has_its_prerequisite_in_the_install_instructions")]
    [InlineData("Intelligence.DciRegressionSuiteTests.The_oath_records_the_invocation_that_runs_the_dci_suite")]
    [InlineData("Intelligence.ToolRiskClassifierTests.Design_ward_inventory_matches_every_known_tool_and_names_no_ward_decision")]
    public void Documentation_qualification_keeps_contracts_outside_documentation_named_classes(string methodName)
    {
        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), static job => job.Id == "build-test");

        string execution = Assert.Single(
            lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split("      - name:", StringSplitOptions.None),
            static step => step.StartsWith(" Test documentation contracts\n", StringComparison.Ordinal));

        string fullName = "RetroDownfall.Arcanum.Tests." + methodName;

        (string FullName, string[] Categories) method = Assert.Single(
            ArcanumTestMethodCategories(), candidate => candidate.FullName == fullName);

        string filter = Assert.Single(Regex.Matches(execution, "--filter \"(?<filter>[^\"]+)\""))
            .Groups["filter"].Value;

        FilterExpressionWrapper expression = new(filter);

        Assert.Null(expression.ParseError);

        Assert.True(expression.Evaluate(property => property switch
        {
            "FullyQualifiedName" => method.FullName,
            "Category" => method.Categories,
            _ => null,
        }), $"Documentation qualification omits {fullName}.");
    }

    /// <summary>
    /// The runtime identifier has to be an argument of the publish command. Checking the rest of the
    /// lane body instead would pass a publish that lost or mis-set its <c>-r</c> as long as any later
    /// step happened to repeat the same text.
    /// </summary>
    [Fact]
    public void The_publish_runtime_identifier_check_reads_only_the_publish_command()
    {
        const string publishCommand = "dotnet publish src/RetroDownfall.Arcanum.Cli/RetroDownfall.Arcanum.Cli.csproj -c Release";

        string laneWithRid = $"{publishCommand} -r win-x64 --self-contained true -o out\nexport ARCANUM_PUBLISHED_EXECUTABLE=out/a.exe\n";

        Assert.True(PublishCommandNamesRuntimeIdentifier(laneWithRid, laneWithRid.IndexOf("dotnet publish", StringComparison.Ordinal), "win-x64"));

        string laneWithoutRid = $"{publishCommand} --self-contained true -o out\n# built with -r win-x64\n";

        Assert.False(
            PublishCommandNamesRuntimeIdentifier(laneWithoutRid, laneWithoutRid.IndexOf("dotnet publish", StringComparison.Ordinal), "win-x64"),
            "A later line that repeats the text must not satisfy the publish command.");

        string laneWithWrongRid = $"{publishCommand} -r win-x64abc --self-contained true\n";

        Assert.False(
            PublishCommandNamesRuntimeIdentifier(laneWithWrongRid, laneWithWrongRid.IndexOf("dotnet publish", StringComparison.Ordinal), "win-x64"),
            "A runtime identifier that only starts with the expected one is a different identifier.");

        string laneWithContinuations = "dotnet publish src/App.csproj `\n  -c Release `\n  -r win-arm64 `\n  -o out\n";

        Assert.True(PublishCommandNamesRuntimeIdentifier(laneWithContinuations, 0, "win-arm64"));
    }

    /// <summary>
    /// Whether the command that starts at <paramref name="publishIndex"/> carries <c>-r {rid}</c> as
    /// a whole argument. The command ends at the first line that is not continued with a trailing
    /// backtick (PowerShell) or backslash (shell).
    /// </summary>
    private static bool PublishCommandNamesRuntimeIdentifier(string laneBody, int publishIndex, string rid)
    {
        string command = laneBody[publishIndex..]
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("`\n", " ", StringComparison.Ordinal)
            .Replace("\\\n", " ", StringComparison.Ordinal);

        int end = command.IndexOf('\n', StringComparison.Ordinal);

        if (end >= 0)
        {
            command = command[..end];
        }

        return Regex.IsMatch(
            command,
            $@"(?<=\s)-r {Regex.Escape(rid)}(?=\s|$)",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData("windows-suite", "win-x64")]
    [InlineData("windows-arm64-suite", "win-arm64")]
    public void Both_windows_lanes_execute_quantized_search_contracts_without_skips(string jobId, string rid)
    {
        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), job => job.Id == jobId);

        string[] steps = lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("      - name:", StringSplitOptions.None);

        string execution = Assert.Single(steps, static step => step.Contains("Test quantized search", StringComparison.Ordinal));

        string[] requiredClasses =
        [
            "RetroDownfall.Arcanum.Tests.Primitives.QuantizedEmbeddingCodecTests",
            "RetroDownfall.Arcanum.Tests.Data.SagaQuantizedTransactionTests",
            "RetroDownfall.Arcanum.Tests.Weave.QuantizedDivinationTests",
            "RetroDownfall.Arcanum.Tests.Weave.QuantizedEmbeddingLifecycleTests",
            "RetroDownfall.Arcanum.Tests.Weave.DivinationAllocationTests",
            "RetroDownfall.Arcanum.Tests.Weave.SessionAttachmentRetrievalQueryPlanTests",
            "RetroDownfall.Arcanum.Tests.Api.Tower.SessionDivinationEndpointTests",
            "RetroDownfall.Arcanum.Tests.Platform.WindowsCiSurfaceTests",
        ];

        Assert.Contains("-c Release --no-build --no-restore", execution, StringComparison.Ordinal);

        Assert.Contains("--logger \"trx;LogFileName=quantized-search-" + rid + ".trx\"", execution, StringComparison.Ordinal);

        Assert.Contains("--results-directory .tmp/windows-quantized-search-" + rid, execution, StringComparison.Ordinal);

        Assert.Contains("$results.Count -eq 0", execution, StringComparison.Ordinal);

        Assert.Contains("$_.outcome -ne 'Passed'", execution, StringComparison.Ordinal);

        Assert.Contains("$_.testId -in $ids", execution, StringComparison.Ordinal);

        Assert.Contains("$_.TestMethod.className -eq $class", execution, StringComparison.Ordinal);

        Assert.Contains("$ids.Count -eq 0", execution, StringComparison.Ordinal);

        Assert.Contains("Windows_ci_lane_uses_the_expected_native_runtime_identifier", execution, StringComparison.Ordinal);

        IReadOnlyList<TestMethodIdentity> methods = ArcanumTestMethods();

        foreach (string requiredClass in requiredClasses)
        {
            Assert.Contains("'" + requiredClass + "'", execution, StringComparison.Ordinal);

            Assert.Contains("FullyQualifiedName~" + requiredClass, execution, StringComparison.Ordinal);

            Assert.Contains(methods, method => method.FullName.StartsWith(requiredClass + ".", StringComparison.Ordinal));
        }

        Assert.DoesNotContain("continue-on-error:", execution, StringComparison.Ordinal);

        Assert.DoesNotContain("        if:", execution, StringComparison.Ordinal);

        string artifact = Assert.Single(steps, step => step.Contains("name: windows-quantized-search-" + rid, StringComparison.Ordinal));

        Assert.Contains("if: always()", artifact, StringComparison.Ordinal);

        Assert.Contains("path: .tmp/windows-quantized-search-" + rid + "/", artifact, StringComparison.Ordinal);

        Assert.Contains("if-no-files-found: error", artifact, StringComparison.Ordinal);

        Assert.True(Array.IndexOf(steps, artifact) > Array.IndexOf(steps, execution));
    }

    [Theory]
    [InlineData("windows-suite", "win-x64")]
    [InlineData("windows-arm64-suite", "win-arm64")]
    public void Both_windows_lanes_execute_the_long_rest_contracts_with_retained_trx(string jobId, string rid)
    {
        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), job => job.Id == jobId);

        string[] steps = lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("      - name:", StringSplitOptions.None);

        string execution = Assert.Single(steps, static step => step.Contains("Test Long Rest", StringComparison.Ordinal));

        Assert.Contains("dotnet test tests/RetroDownfall.Arcanum.Tests/RetroDownfall.Arcanum.Tests.csproj", execution, StringComparison.Ordinal);

        Assert.Contains("-c Release --no-build --no-restore", execution, StringComparison.Ordinal);

        Assert.Contains("--blame-hang-timeout 15m --blame-hang-dump-type none", execution, StringComparison.Ordinal);

        Assert.Contains("Category!=Perf", execution, StringComparison.Ordinal);

        Assert.Contains("Category!=HostedProducerAnalysis", execution, StringComparison.Ordinal);

        Assert.Contains("Category!=LongRestScaleProbe", execution, StringComparison.Ordinal);

        (string Operator, string Name)[] entries = TestFilterEntry.Matches(execution)
            .Select(static match => (match.Groups["operator"].Value, match.Groups["name"].Value))
            .ToArray();

        Assert.Equal(
            new[]
            {
                ("~", "RetroDownfall.Arcanum.Tests.LongRest."),
                ("~", "RetroDownfall.Arcanum.Tests.Intelligence.LongRest"),
                ("=", "RetroDownfall.Arcanum.Tests.Platform.WindowsCiSurfaceTests.Windows_ci_lane_uses_the_expected_native_runtime_identifier"),
            }.OrderBy(static entry => entry.Item2, StringComparer.Ordinal),
            entries.OrderBy(static entry => entry.Name, StringComparer.Ordinal));

        // Resolve the selection against the compiled tests, so an empty renamed pattern cannot
        // produce a green lane that has stopped exercising discovery, recovery or provider contracts.
        IReadOnlyList<TestMethodIdentity> methods = ArcanumTestMethods();

        foreach ((string filterOperator, string name) in entries)
        {
            Assert.Contains(methods, method => filterOperator == "="
                ? string.Equals(method.FullName, name, StringComparison.Ordinal)
                : method.FullName.Contains(name, StringComparison.Ordinal));
        }

        // The step fails on any skipped result, so a selected test of an opt-in category (one that skips unless a variable is set) has to be
        // excluded by name. Every category a selected test carries is either excluded by this filter or one the lane is meant to run, so the next
        // opt-in category fails here and not in the lane.
        HashSet<string> excludedCategories = ExcludedCategory.Matches(execution)
            .Select(static match => match.Groups["category"].Value)
            .ToHashSet(StringComparer.Ordinal);

        foreach ((string fullName, string[] categories) in ArcanumTestMethodCategories())
        {
            bool selected = entries.Any(entry => entry.Operator == "="
                ? string.Equals(fullName, entry.Name, StringComparison.Ordinal)
                : fullName.Contains(entry.Name, StringComparison.Ordinal));

            if (!selected)
            {
                continue;
            }

            foreach (string category in categories)
            {
                Assert.True(
                    excludedCategories.Contains(category) || CategoriesTheWindowsLongRestStepRuns.Contains(category),
                    $"{fullName} carries the category {category}, which the Test Long Rest step neither excludes nor is meant to run.");
            }
        }

        Assert.Contains("--logger \"trx;LogFileName=long-rest-" + rid + ".trx\"", execution, StringComparison.Ordinal);

        Assert.Contains("--results-directory .tmp/windows-long-rest-" + rid, execution, StringComparison.Ordinal);

        Assert.DoesNotContain("continue-on-error:", execution, StringComparison.Ordinal);

        Assert.DoesNotContain("        if:", execution, StringComparison.Ordinal);

        string artifact = Assert.Single(steps, step => step.Contains("name: windows-long-rest-" + rid, StringComparison.Ordinal));

        Assert.Contains("uses: actions/upload-artifact@", artifact, StringComparison.Ordinal);

        Assert.Contains("if: always()", artifact, StringComparison.Ordinal);

        Assert.Contains("path: .tmp/windows-long-rest-" + rid + "/", artifact, StringComparison.Ordinal);

        Assert.Contains("if-no-files-found: error", artifact, StringComparison.Ordinal);

        Assert.Contains("retention-days: 14", artifact, StringComparison.Ordinal);

        Assert.True(Array.IndexOf(steps, artifact) > Array.IndexOf(steps, execution));
    }

    [Theory]
    [InlineData("windows-suite", "win-x64")]
    [InlineData("windows-arm64-suite", "win-arm64")]
    public void Both_windows_lanes_require_the_sdk_and_test_process_to_be_native(string jobId, string rid)
    {
        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), job => job.Id == jobId);

        Assert.Contains("ARCANUM_EXPECTED_WINDOWS_RID: " + rid, lane.Body, StringComparison.Ordinal);

        string[] steps = lane.Body.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split("      - name:", StringSplitOptions.None);

        string sdk = Assert.Single(steps, step => step.Contains("Assert the SDK is native to " + rid, StringComparison.Ordinal));

        Assert.Contains("dotnet --info", sdk, StringComparison.Ordinal);

        Assert.Contains("$match.Groups['rid'].Value -ne '" + rid + "'", sdk, StringComparison.Ordinal);

        Assert.Contains(".tmp/windows-long-rest-" + rid + "/sdk-info.txt", sdk, StringComparison.Ordinal);

        string build = Assert.Single(steps, static step => step.Contains("Restore and build Arcanum + Compendium", StringComparison.Ordinal));

        Assert.True(Array.IndexOf(steps, sdk) < Array.IndexOf(steps, build));
    }

    private const string ArcanumTestNamespacePrefix = "RetroDownfall.Arcanum.Tests.";

    private const string CompendiumTestNamespacePrefix = "RetroDownfall.Compendium.Ux.Tests.";

    private static readonly Regex TestFilterEntry = new(
        @"FullyQualifiedName(?<operator>[=~])(?<name>[A-Za-z0-9_.]+)",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    private static readonly Regex ExcludedCategory = new(
        @"Category!=(?<category>[A-Za-z0-9_]+)",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// The only category a test in the Windows Long Rest selection carries without being excluded. It runs, and it never skips for want of an
    /// opt-in variable.
    /// </summary>
    private static readonly string[] CategoriesTheWindowsLongRestStepRuns = ["Integration"];

    /// <summary>
    /// A <c>dotnet test --filter</c> alternative that matches nothing is not an error, so renaming a
    /// method the Windows lane names by exact <c>FullyQualifiedName=</c> leaves the lane green while
    /// it silently runs one test fewer. The workflow-text test above compares the workflow to a copy
    /// of itself and cannot see that; this one resolves every exact entry in <c>ci.yml</c> against
    /// the real test code. A Windows ACL, reparse-point, or hard-link security test can otherwise
    /// drop out of the only Windows evidence with no signal.
    /// </summary>
    [Fact]
    public void Every_exact_windows_filter_names_an_existing_test_method()
    {
        string repositoryRoot = FindRepositoryRoot();

        string[] exactNames = FilterEntries(repositoryRoot, "=")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(exactNames);

        IReadOnlyList<TestMethodIdentity> arcanum = ArcanumTestMethods();

        IReadOnlyList<TestMethodIdentity> compendium = CompendiumTestMethods(repositoryRoot);

        List<string> offenders = [];

        foreach (string name in exactNames)
        {
            IReadOnlyList<TestMethodIdentity> candidates = name.StartsWith(ArcanumTestNamespacePrefix, StringComparison.Ordinal)
                ? arcanum
                : name.StartsWith(CompendiumTestNamespacePrefix, StringComparison.Ordinal)
                    ? compendium
                    : [];

            int matches = candidates.Count(candidate => string.Equals(candidate.FullName, name, StringComparison.Ordinal));

            if (matches != 1)
            {
                offenders.Add($"{name} resolves to {matches} test method(s)");
            }
        }

        Assert.True(
            offenders.Count == 0,
            "ci.yml selects a test by exact name that no longer resolves to exactly one [Fact], "
            + "[SkippableFact], or [Theory], so the lane silently runs without it. Update the "
            + "workflow and the test together:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// The class-level counterpart: a <c>FullyQualifiedName~</c> entry whose class or method was
    /// renamed matches nothing, and the Windows lane (or the macOS workspace-check lane) then runs
    /// without the whole class.
    /// </summary>
    [Fact]
    public void Every_contains_filter_in_ci_matches_at_least_one_test_method()
    {
        string repositoryRoot = FindRepositoryRoot();

        string[] containsNames = FilterEntries(repositoryRoot, "~")
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(containsNames);

        IReadOnlyList<TestMethodIdentity> arcanum = ArcanumTestMethods();

        IReadOnlyList<TestMethodIdentity> forge = SourceTestMethods(repositoryRoot, "RetroDownfall.TheForge.Tests");

        List<string> offenders = [];

        foreach (string name in containsNames)
        {
            IReadOnlyList<TestMethodIdentity> candidates = name.StartsWith("RetroDownfall.TheForge.Tests.", StringComparison.Ordinal)
                ? forge : arcanum;

            if (!candidates.Any(candidate => candidate.FullName.Contains(name, StringComparison.Ordinal)))
            {
                offenders.Add(name);
            }
        }

        Assert.True(
            offenders.Count == 0,
            "ci.yml selects tests by a name fragment that matches no test method, so the lane "
            + "silently runs without them:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// The converse of the two checks above. They prove every name the Windows lanes select still
    /// resolves; nothing proved that a test which can only run on Windows is selected at all. A test
    /// gated by <c>Skip.IfNot(OperatingSystem.IsWindows())</c> (or skipped for a case when the host
    /// is not Windows) reports a green skip on macOS, so a Windows lane that does not select it means
    /// no CI job ever executes it. Both Windows lanes must select every such test, by class or by
    /// exact name.
    /// </summary>
    [Fact]
    public void Every_windows_gated_test_is_selected_by_both_windows_lanes()
    {
        string repositoryRoot = FindRepositoryRoot();

        IReadOnlyList<string> gated = WindowsGatedArcanumTestMethods(repositoryRoot);

        Assert.NotEmpty(gated);

        HashSet<string> known = ArcanumTestMethods()
            .Select(static method => method.FullName)
            .ToHashSet(StringComparer.Ordinal);

        Assert.All(gated, name => Assert.Contains(name, known));

        IReadOnlyList<WorkflowJob> jobs = ContinuousIntegrationJobs(repositoryRoot);

        List<string> offenders = [];

        foreach (string jobId in new[] { "windows-suite", "windows-arm64-suite" })
        {
            WorkflowJob lane = Assert.Single(jobs, job => job.Id == jobId);

            string command = Assert.Single(lane.Body.Split('\n'), static line => line.Contains("Category!=HostedProducerAnalysis&(", StringComparison.Ordinal));

            (string Operator, string Name)[] entries = TestFilterEntry.Matches(command)
                .Select(static match => (match.Groups["operator"].Value, match.Groups["name"].Value))
                .ToArray();

            foreach (string name in gated)
            {
                bool selected = entries.Any(entry => entry.Operator == "="
                    ? string.Equals(entry.Name, name, StringComparison.Ordinal)
                    : name.Contains(entry.Name, StringComparison.Ordinal));

                if (!selected)
                {
                    offenders.Add($"{jobId} does not select {name}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A test that only runs on Windows is selected by no Windows lane, so no CI job ever "
            + "executes it. Add it to both Windows filters in ci.yml and to "
            + nameof(Windows_runtime_selection_retains_native_security_and_operating_system_contracts)
            + ":"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// The gate detector the test above relies on: it must see the single-line and the wrapped
    /// <c>Skip.IfNot</c> forms and a per-case <c>Skip.If</c>, and must not mistake the opposite gate
    /// (skip on Windows) or a mention inside a string for a Windows-only test.
    /// </summary>
    [Fact]
    public void The_windows_gate_detector_recognises_only_windows_only_skips()
    {
        static bool Detects(string statement) =>
            CSharpSyntaxTree.ParseText($"class C {{ void M() {{ {statement} }} }}")
                .GetRoot()
                .DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Any(IsWindowsOnlySkip);

        Assert.True(Detects("Skip.IfNot(OperatingSystem.IsWindows(), \"reason\");"));

        Assert.True(Detects("Skip.IfNot(\n    OperatingSystem.IsWindows(),\n    \"reason\");"));

        Assert.True(Detects("Skip.IfNot(global::System.OperatingSystem.IsWindows());"));

        Assert.True(Detects("Skip.If(alias == \"windows-case\" && !OperatingSystem.IsWindows(), \"reason\");"));

        Assert.False(Detects("Skip.If(OperatingSystem.IsWindows(), \"POSIX only\");"));

        Assert.False(Detects("Skip.If(\n    !OperatingSystem.IsMacOS()\n        && !OperatingSystem.IsLinux()\n        && !OperatingSystem.IsWindows(),\n    \"Unsupported operating system.\");"));

        Assert.False(Detects("Skip.IfNot(OperatingSystem.IsMacOS(), \"macOS only\");"));

        Assert.False(Detects("string text = \"Skip.IfNot(OperatingSystem.IsWindows())\";"));
    }

    /// <summary>
    /// Every Arcanum test method whose body skips unless the host is Windows, named as
    /// <c>dotnet test</c> names it (namespace, nested types joined by <c>+</c>, method).
    /// </summary>
    private static IReadOnlyList<string> WindowsGatedArcanumTestMethods(string repositoryRoot)
    {
        string directory = Path.Combine(repositoryRoot, "tests", "RetroDownfall.Arcanum.Tests");

        Assert.True(Directory.Exists(directory), $"Missing Arcanum test project: {directory}");

        string[] attributeNames = ["Fact", "SkippableFact", "Theory", "SkippableTheory"];

        List<string> methods = [];

        foreach (string file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            SyntaxNode root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();

            foreach (MethodDeclarationSyntax method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                bool isTest = method.AttributeLists
                    .SelectMany(static list => list.Attributes)
                    .Any(attribute => attributeNames.Contains(attribute.Name.ToString().Replace("Attribute", string.Empty, StringComparison.Ordinal)));

                if (!isTest || !method.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(IsWindowsOnlySkip))
                {
                    continue;
                }

                string? declaredNamespace = method.Ancestors()
                    .OfType<BaseNamespaceDeclarationSyntax>()
                    .FirstOrDefault()
                    ?.Name.ToString();

                string[] types = method.Ancestors()
                    .OfType<TypeDeclarationSyntax>()
                    .Reverse()
                    .Select(static type => type.Identifier.Text)
                    .ToArray();

                Assert.False(
                    declaredNamespace is null || types.Length == 0,
                    $"{file}: {method.Identifier.Text} is not declared in a namespace-qualified type.");

                methods.Add($"{declaredNamespace}.{string.Join('+', types)}.{method.Identifier.Text}");
            }
        }

        return methods;
    }

    /// <summary>
    /// A <c>Skip.IfNot</c> whose condition is exactly <c>OperatingSystem.IsWindows()</c>, or a
    /// <c>Skip.If</c> whose condition carries <c>!OperatingSystem.IsWindows()</c>.
    /// </summary>
    private static bool IsWindowsOnlySkip(InvocationExpressionSyntax invocation)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "Skip" } } access
            || invocation.ArgumentList.Arguments.Count == 0)
        {
            return false;
        }

        ExpressionSyntax condition = invocation.ArgumentList.Arguments[0].Expression;

        if (access.Name.Identifier.Text == "IfNot")
        {
            return string.Equals(OperatingSystemCheckText(condition), "OperatingSystem.IsWindows()", StringComparison.Ordinal);
        }

        if (access.Name.Identifier.Text != "If")
        {
            return false;
        }

        // Skip.If(a && b && ...) skips on every host where all conjuncts hold. With a conjunct of
        // !OperatingSystem.IsWindows() and no other negated host check, only Windows can run it; a
        // chain such as !IsMacOS() && !IsLinux() && !IsWindows() still runs on macOS.
        List<string> conjuncts = [];

        CollectConjuncts(condition, conjuncts);

        string[] negatedHostChecks = conjuncts
            .Where(static conjunct => conjunct.StartsWith("!OperatingSystem.Is", StringComparison.Ordinal))
            .ToArray();

        return negatedHostChecks is ["!OperatingSystem.IsWindows()"];
    }

    private static void CollectConjuncts(ExpressionSyntax expression, List<string> conjuncts)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is BinaryExpressionSyntax binary && binary.IsKind(SyntaxKind.LogicalAndExpression))
        {
            CollectConjuncts(binary.Left, conjuncts);

            CollectConjuncts(binary.Right, conjuncts);

            return;
        }

        conjuncts.Add(OperatingSystemCheckText(expression));
    }

    private static string OperatingSystemCheckText(ExpressionSyntax expression) =>
        string.Concat(expression.ToString().Where(static character => !char.IsWhiteSpace(character)))
            .Replace("global::System.", string.Empty, StringComparison.Ordinal);

    private sealed record TestMethodIdentity(string FullName);

    private static IEnumerable<string> FilterEntries(string repositoryRoot, string filterOperator)
    {
        foreach (Match match in TestFilterEntry.Matches(WorkflowText(repositoryRoot)))
        {
            if (match.Groups["operator"].Value == filterOperator)
            {
                yield return match.Groups["name"].Value;
            }
        }
    }

    private static IReadOnlyList<TestMethodIdentity> ArcanumTestMethods() =>
        typeof(ContinuousIntegrationWorkflowTests).Assembly
            .GetTypes()
            .Where(static type => type.FullName is not null)
            .SelectMany(static type => type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(static method => method.IsDefined(typeof(FactAttribute), inherit: true))
                .Select(method => new TestMethodIdentity($"{type.FullName}.{method.Name}")))
            .ToArray();

    /// <summary>
    /// Every test method of the Arcanum assembly with the <c>Category</c> traits its class and the method itself carry.
    /// </summary>
    private static IReadOnlyList<(string FullName, string[] Categories)> ArcanumTestMethodCategories() =>
        typeof(ContinuousIntegrationWorkflowTests).Assembly
            .GetTypes()
            .Where(static type => type.FullName is not null)
            .SelectMany(static type => type
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(static method => method.IsDefined(typeof(FactAttribute), inherit: true))
                .Select(method => (
                    FullName: $"{type.FullName}.{method.Name}",
                    Categories: TraitCategories(type).Concat(TraitCategories(method)).Distinct(StringComparer.Ordinal).ToArray())))
            .ToArray();

    private static IEnumerable<string> TraitCategories(MemberInfo member) =>
        member.GetCustomAttributesData()
            .Where(static attribute => attribute.AttributeType == typeof(TraitAttribute)
                && attribute.ConstructorArguments is [{ Value: "Category" }, { Value: string }])
            .Select(static attribute => (string)attribute.ConstructorArguments[1].Value!);

    /// <summary>
    /// The Compendium suite is a separate assembly this project does not reference, so its test
    /// methods are read from source: every method carrying a fact or theory attribute inside a
    /// namespace-qualified class. The Forge suite is inventoried the same way.
    /// </summary>
    private static IReadOnlyList<TestMethodIdentity> CompendiumTestMethods(string repositoryRoot) =>
        SourceTestMethods(repositoryRoot, "RetroDownfall.Compendium.Tests");

    private static IReadOnlyList<TestMethodIdentity> SourceTestMethods(string repositoryRoot, string project)
    {
        string directory = Path.Combine(repositoryRoot, "tests", project);

        Assert.True(Directory.Exists(directory), $"Missing test project: {directory}");

        string[] attributeNames = ["Fact", "SkippableFact", "Theory", "SkippableTheory"];

        List<TestMethodIdentity> methods = [];

        foreach (string file in Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            {
                continue;
            }

            SyntaxNode root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();

            foreach (ClassDeclarationSyntax type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                string? declaredNamespace = type.Ancestors()
                    .OfType<BaseNamespaceDeclarationSyntax>()
                    .FirstOrDefault()
                    ?.Name.ToString();

                if (declaredNamespace is null)
                {
                    continue;
                }

                foreach (MethodDeclarationSyntax method in type.Members.OfType<MethodDeclarationSyntax>())
                {
                    bool isTest = method.AttributeLists
                        .SelectMany(static list => list.Attributes)
                        .Any(attribute => attributeNames.Contains(attribute.Name.ToString().Replace("Attribute", string.Empty, StringComparison.Ordinal)));

                    if (isTest)
                    {
                        methods.Add(new TestMethodIdentity($"{declaredNamespace}.{type.Identifier.Text}.{method.Identifier.Text}"));
                    }
                }
            }
        }

        return methods;
    }

    [Fact]
    public void Windows_arm64_checks_real_compiler_inputs_without_repeating_source_traversal()
    {
        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), static job => job.Id == "windows-arm64-suite");

        string[] methods =
        [
            "ProductionCompilationsResolveGeneratedJsonSymbols",
            "ProductionCompilerGraphUsesCanonicalProjectReferences",
            "ProductionIncludesEveryFirstPartyDependencyAndApiCliRoots",
        ];

        string expected = string.Join('|', methods.Select(static method => "FullyQualifiedName=RetroDownfall.Arcanum.Tests.Operations.HostedGrimoireProducerInventoryTests." + method));

        Assert.Contains("--filter \"Category!=Perf&(" + expected + ")\"", lane.Body, StringComparison.Ordinal);

        Assert.Contains(ResolvedSdkInput, lane.Body, StringComparison.Ordinal);

        Assert.Contains("Assert the SDK is native to win-arm64", lane.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Full_qualification_macos_aot_lane_builds_and_executes_the_dedicated_admission_smoke()
    {
        WorkflowJob[] matching = ContinuousIntegrationJobs(FindRepositoryRoot())
            .Where(static job => job.RunsOn.StartsWith("macos", StringComparison.Ordinal))
            .Where(static job => !job.IsConditional || IsFullQualificationOnly(job))
            .Where(static job => job.Body.Contains(
                "Build the Grimoire admission benchmark host",
                StringComparison.Ordinal))
            .ToArray();

        WorkflowJob lane = Assert.Single(matching);

        const string project = "tests/RetroDownfall.Arcanum.GrimoireAdmission.Benchmarks/"
            + "RetroDownfall.Arcanum.GrimoireAdmission.Benchmarks.csproj";

        int sdk = lane.Body.IndexOf(ResolvedSdkInput, StringComparison.Ordinal);

        int build = lane.Body.IndexOf("dotnet build " + project, StringComparison.Ordinal);

        int smoke = lane.Body.IndexOf(
            "./scripts/benchmark-grimoire-admission.sh --smoke",
            StringComparison.Ordinal);

        Assert.True(sdk >= 0, "The benchmark lane must pin the serviced Native AOT SDK.");

        Assert.True(build > sdk, "The dedicated host must be built after SDK setup.");

        Assert.True(smoke > build, "The published Native AOT smoke must run after the clean host build.");

        Assert.Contains("-c Debug", lane.Body, StringComparison.Ordinal);

        Assert.Contains("--no-incremental", lane.Body, StringComparison.Ordinal);

        string benchmarkBuild = lane.Body[build..smoke];

        Assert.Contains(
            "-p:RestoreLockedMode=true",
            benchmarkBuild,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Macos_full_suite_checks_out_the_history_its_regression_tests_use()
    {
        WorkflowJob lane = Assert.Single(
            ContinuousIntegrationJobs(FindRepositoryRoot()),
            static job =>
                job.RunsOn.StartsWith("macos", StringComparison.Ordinal)
                && job.Body.Contains("./scripts/coverage.sh --threshold", StringComparison.Ordinal));

        int checkout = lane.Body.IndexOf("uses: actions/checkout@", StringComparison.Ordinal);

        int fullHistory = lane.Body.IndexOf("fetch-depth: 0", StringComparison.Ordinal);

        int suite = lane.Body.IndexOf("./scripts/coverage.sh --threshold", StringComparison.Ordinal);

        Assert.True(checkout >= 0, "The macOS full-suite lane must check the repository out.");

        Assert.True(
            fullHistory > checkout,
            "The macOS full-suite lane must fetch the historical benchmark fixtures used by its tests.");

        Assert.True(
            suite > fullHistory,
            "The full repository history must be available before the macOS suite starts.");
    }

    /// <summary>
    /// The hermetic SQLCipher targets raise ARCSQLC002 before <c>CopyFilesToOutputDirectory</c>
    /// whenever the RID being built has no checked-in asset — deliberately, with no probe and no
    /// fallback. A lane that sets .NET up on such a runner therefore dies at the first
    /// <c>dotnet build</c> and never reaches a single test, so it has to be gated on the manifest
    /// rather than presented as a check that merely happens to be red.
    /// </summary>
    /// <remarks>
    /// Every workflow, not only <c>ci.yml</c>. A <c>workflow_dispatch:</c> release pipeline fails
    /// no pull request, which is exactly what makes it worse: the breakage is invisible until an
    /// operator reaches for it to cut a build, and then it presents as a packaging failure at the
    /// moment a release is wanted rather than as a missing prerequisite. Gating on the manifest
    /// states the prerequisite up front and restores the lane by itself once the asset lands.
    /// </remarks>
    [Fact]
    public void No_workflow_builds_on_a_runner_whose_native_sqlcipher_asset_is_missing()
    {
        string repositoryRoot = FindRepositoryRoot();

        List<string> offenders = [];

        foreach (string workflow in WorkflowFiles(repositoryRoot))
        {
            foreach (WorkflowJob job in JobsIn(workflow))
            {
                if (!job.Body.Contains("uses: ./.github/actions/setup-dotnet", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (string rid in RuntimeIdentifiersFor(job.RunsOn))
                {
                    if (HasVerifiedNativeSqlCipherAsset(repositoryRoot, rid)
                        || job.IsConditional && !IsFullQualificationOnly(job))
                    {
                        continue;
                    }

                    offenders.Add(
                        $"{Path.GetFileName(workflow)}: {job.Id} (runs-on: {job.RunsOn}, needs a "
                        + $"verified {rid} asset)");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A workflow job builds .NET on a runtime identifier whose hermetic SQLCipher asset is "
            + "not checked in and verified, so it fails with ARCSQLC002 before any test runs. Gate "
            + "the job on the manifest status so it returns automatically once the asset lands:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    private static readonly Regex GatedOnRuntimeIdentifier = new(
        @"outputs\.(?<rid>(?:linux|osx|win)-[a-z0-9]+)",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(5));

    /// <summary>
    /// A job gated on a runtime identifier the manifest does not ship can never run: the gate is
    /// read from the manifest, so the job skips on every dispatch and reads as a dormant feature
    /// instead of a deleted one. The private beta workflow kept a Linux packaging job in exactly that
    /// state, beside a second and weaker Windows release path.
    /// </summary>
    [Fact]
    public void No_workflow_job_is_gated_on_a_rid_absent_from_the_manifest()
    {
        string repositoryRoot = FindRepositoryRoot();

        IReadOnlyList<string> shipped = ShippingRuntimeIdentifiers(repositoryRoot);

        List<string> offenders = [];

        foreach (string workflow in WorkflowFiles(repositoryRoot))
        {
            foreach (WorkflowJob job in JobsIn(workflow))
            {
                foreach (string line in job.Body.Split('\n'))
                {
                    if (WorkflowIndentOf(line) != 4 || !line.Trim().StartsWith("if:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    foreach (Match match in GatedOnRuntimeIdentifier.Matches(line))
                    {
                        string rid = match.Groups["rid"].Value;

                        if (!shipped.Contains(rid, StringComparer.Ordinal))
                        {
                            offenders.Add($"{Path.GetFileName(workflow)}: {job.Id} is gated on {rid}");
                        }
                    }
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A workflow job is gated on a runtime identifier native-source-manifest.json does not "
            + "ship, so it can never run. Delete it, or add the RID and its verified asset:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// A test project the solution carries but no lane executes is a suite whose failures nobody
    /// ever sees. Whole-project exclusions are invisible in a way per-test <c>Skip</c> is not: they
    /// leave no trace in any test report, so nothing distinguishes a quarantined suite from one that
    /// passes.
    /// </summary>
    [Fact]
    public void Ci_runs_every_test_project_the_solution_carries()
    {
        string repositoryRoot = FindRepositoryRoot();

        IReadOnlySet<string> executed = ProjectsCiRunsTestsFor(repositoryRoot);

        List<string> offenders = [];

        foreach (XElement project in
            XDocument.Load(Path.Combine(repositoryRoot, "RetroDownfall.Arcanum.slnx"))
                .Descendants("Project"))
        {
            string path = (project.Attribute("Path")?.Value ?? string.Empty).Replace('\\', '/');

            if (!path.StartsWith("tests/", StringComparison.Ordinal))
            {
                continue;
            }

            if (!executed.Contains(path))
            {
                offenders.Add(path);
            }
        }

        Assert.True(
            offenders.Count == 0,
            "A test project in RetroDownfall.Arcanum.slnx is never executed by "
            + ".github/workflows/ci.yml, so every assertion it makes is dark on every lane:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// Projects named as the target of a <c>dotnet test</c> invocation in the workflow. Line
    /// continuations are folded first because both the bash (<c>\</c>) and pwsh (<c>`</c>) steps put
    /// the project and its flags on separate physical lines.
    /// </summary>
    private static IReadOnlySet<string> ProjectsCiRunsTestsFor(string repositoryRoot)
    {
        string workflow = File
            .ReadAllText(Path.Combine(repositoryRoot, ".github", "workflows", "ci.yml"))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("`\n", " ", StringComparison.Ordinal)
            .Replace("\\\n", " ", StringComparison.Ordinal);

        HashSet<string> tested = new(StringComparer.Ordinal);

        foreach (string line in workflow.Split('\n'))
        {
            int start = line.IndexOf("dotnet test", StringComparison.Ordinal);

            if (start < 0)
            {
                continue;
            }

            foreach (string token in
                line[start..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.EndsWith(".csproj", StringComparison.Ordinal))
                {
                    _ = tested.Add(token.Replace('\\', '/'));
                }
            }
        }

        return tested;
    }

    /// <summary>
    /// A Linux package manager inside a macOS job is a stale ubuntu-to-macOS migration, and it wedges
    /// the job at that step before it reaches the work it exists to do. The failure is loud, which is
    /// exactly why it gets normalised: the lane is red on every single run, so nobody reads it.
    /// </summary>
    [Theory]

    [InlineData("apt-get")]

    [InlineData("apt install")]

    [InlineData("yum ")]

    public void Macos_lanes_never_install_tools_with_a_linux_package_manager(string packageManager)
    {
        List<string> offenders = [];

        foreach (WorkflowJob job in ContinuousIntegrationJobs(FindRepositoryRoot()))
        {
            if (!job.RunsOn.StartsWith("macos", StringComparison.Ordinal))
            {
                continue;
            }

            if (job.Body.Contains(packageManager, StringComparison.Ordinal))
            {
                offenders.Add($"{job.Id} (runs-on: {job.RunsOn})");
            }
        }

        Assert.True(
            offenders.Count == 0,
            $"A macOS CI job installs a tool with '{packageManager}', which does not exist on a "
            + "macOS runner, so the step fails and the job never reaches the work it exists to do. "
            + "Use `brew install` instead:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// Ripgrep is required explicitly because the Native AOT warning scan fails closed without it.
    /// </summary>
    [Fact]
    public void Every_macos_lane_running_the_aot_il_gate_installs_ripgrep()
    {
        const string requirement = "brew install ripgrep";
        List<string> offenders = [];

        foreach (WorkflowJob job in ContinuousIntegrationJobs(FindRepositoryRoot()))
        {
            if (!job.Body.Contains("verify-aot-il-warnings.sh", StringComparison.Ordinal))
            {
                continue;
            }

            if (!job.RunsOn.StartsWith("macos", StringComparison.Ordinal))
            {
                continue;
            }

            if (!job.Body.Contains(requirement, StringComparison.Ordinal))
            {
                offenders.Add(job.Id);
            }
        }

        Assert.True(
            offenders.Count == 0,
            $"A CI job runs the AOT compatibility gate without '{requirement}'. Without ripgrep "
            + "the warning scan cannot run:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// The runtime suite's warning-scan fixtures (the published-apphost verifier's and the local
    /// Ollama qualification wrappers' contract tests) run the real ripgrep, and the macOS runner
    /// image does not ship it. Without the install six of those tests fail on the hosted runner for
    /// want of a tool, and only after the better part of two hours of suite. The install must also
    /// come before the step that runs the suite, or it is a step that fixes nothing.
    /// </summary>
    [Fact]
    public void The_macos_build_test_lane_installs_ripgrep_before_it_runs_the_runtime_suite()
    {
        const string requirement = "brew install ripgrep";

        const string suite = "./scripts/coverage.sh";

        WorkflowJob lane = Assert.Single(ContinuousIntegrationJobs(FindRepositoryRoot()), static job => job.Id == "build-test");

        int install = lane.Body.IndexOf(requirement, StringComparison.Ordinal);

        int runtimeSuite = lane.Body.IndexOf(suite, StringComparison.Ordinal);

        Assert.True(
            runtimeSuite >= 0,
            $"The build-test lane no longer runs `{suite}`, so this pin has nothing to order the ripgrep install against.");

        Assert.True(
            install >= 0,
            $"The build-test lane does not run `{requirement}`. The runtime suite's warning-scan fixtures "
            + "run the real ripgrep, which the macOS runner image does not ship, so they fail for want of it.");

        Assert.True(
            install < runtimeSuite,
            $"The build-test lane installs ripgrep only after the step that runs `{suite}`. The warning-scan "
            + "fixtures in that suite need it already on PATH.");
    }

    /// <summary>
    /// .NET 10.0.12 emits relocation anchors that fix Apple's large-object linker assertion. LLVM
    /// lld rejects those anchors, so every macOS AOT lane must use the serviced SDK's Apple linker
    /// path with the run-resolved stable SDK rather than forcing the legacy bridge.
    /// </summary>
    [Fact]
    public void Macos_native_aot_lanes_use_the_resolved_serviced_sdk_and_its_apple_linker()
    {
        List<string> offenders = [];
        List<string> matching = [];

        foreach (string workflow in WorkflowFiles(FindRepositoryRoot()))
        {
            foreach (WorkflowJob job in JobsIn(workflow))
            {
                if (!job.RunsOn.StartsWith("macos", StringComparison.Ordinal)
                    || (!job.Body.Contains("verify-aot-il-warnings.sh", StringComparison.Ordinal)
                        && !job.Body.Contains("build-arcanum.sh", StringComparison.Ordinal)))
                {
                    continue;
                }

                string identity = $"{Path.GetFileName(workflow)}: {job.Id}";

                matching.Add(identity);

                if (!job.Body.Contains(ResolvedSdkInput, StringComparison.Ordinal)
                    || job.Body.Contains("ld64.lld", StringComparison.Ordinal)
                    || job.Body.Contains("brew install lld", StringComparison.Ordinal))
                {
                    offenders.Add(identity);
                }
            }
        }

        Assert.Contains("release-macos-arm64.yml: release-macos-arm64", matching);

        // The shared minimum must retain the serviced SDK floor that carries the Apple linker path.
        using JsonDocument globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(FindRepositoryRoot(), "global.json")));

        Assert.True(
            Version.Parse(globalJson.RootElement.GetProperty("sdk").GetProperty("version").GetString()!) >= new Version(11, 0, 100),
            "global.json permits an SDK older than the .NET 11 floor 11.0.100 that the macOS Native AOT lanes require.");

        Assert.True(
            offenders.Count == 0,
            "A macOS Native AOT lane does not consume the run-resolved serviced SDK with its compatible Apple "
            + "linker, or still forces LLVM lld:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// A shipping runtime identifier that no lane ever tests is a binary the operator receives on
    /// the strength of a different architecture's evidence. Both Windows RIDs are built, packaged,
    /// signed and released, and for a long time only <c>win-x64</c> was tested: the arm64 build
    /// reached operators with the entire Windows-gated surface dark — Credential Manager, Job
    /// Objects, AppContainer, PATHEXT, NTFS permissions — along with its own hermetic
    /// <c>e_sqlcipher.dll</c> and every P/Invoke that crosses into it.
    /// </summary>
    /// <remarks>
    /// The lane has to exist in the workflow, not necessarily to be running. A RID whose asset went
    /// pending is gated off by the manifest check above and that is the honest answer. What this
    /// refuses is the job's deletion, because nothing else in the repository would report that an
    /// architecture had stopped being tested.
    /// </remarks>
    [Fact]
    public void Every_shipping_windows_architecture_has_a_test_lane()
    {
        string repositoryRoot = FindRepositoryRoot();

        string[] windowsRuntimeIdentifiers = ShippingRuntimeIdentifiers(repositoryRoot)
            .Where(static rid => rid.StartsWith("win-", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(windowsRuntimeIdentifiers);

        IReadOnlyList<WorkflowJob> jobs = ContinuousIntegrationJobs(repositoryRoot);

        List<string> untested = [];

        foreach (string rid in windowsRuntimeIdentifiers)
        {
            bool tested = jobs.Any(job =>
                RuntimeIdentifierFor(job.RunsOn) == rid
                && job.Body.Contains("dotnet test", StringComparison.Ordinal));

            if (!tested)
            {
                untested.Add(rid);
            }
        }

        Assert.True(
            untested.Count == 0,
            "A Windows runtime identifier that native-source-manifest.json ships has no job in "
            + ".github/workflows/ci.yml running the suite on a runner for it, so it is released on "
            + "another architecture's evidence:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, untested));
    }

    /// <summary>
    /// The ordinary shipping publish deliberately suppresses dependency summary diagnostics after
    /// the diagnostic audit has classified their detailed warnings. Running only that ordinary
    /// publish on Windows would therefore let a Windows-only first-party IL warning merge green.
    /// Each shipping RID must run the diagnostic profile on its own native runner before the
    /// warning-free product publish.
    /// </summary>
    [Fact]
    public void Every_shipping_windows_architecture_audits_first_party_aot_diagnostics_before_publish()
    {
        string repositoryRoot = FindRepositoryRoot();

        IReadOnlyList<WorkflowJob> jobs = ContinuousIntegrationJobs(repositoryRoot);

        foreach (string rid in ShippingRuntimeIdentifiers(repositoryRoot)
            .Where(static candidate => candidate.StartsWith("win-", StringComparison.Ordinal)))
        {
            WorkflowJob lane = Assert.Single(
                jobs,
                job =>
                    RuntimeIdentifierFor(job.RunsOn) == rid
                    && job.Body.Contains(
                        $"./scripts/verify-shipping-publish.sh --rid {rid}",
                        StringComparison.Ordinal));

            int audit = lane.Body.IndexOf(
                $"./scripts/verify-aot-il-warnings.sh {rid}",
                StringComparison.Ordinal);
            int ripgrepInstall = lane.Body.IndexOf(
                "choco install ripgrep --version=15.2.0",
                StringComparison.Ordinal);
            int publish = lane.Body.IndexOf(
                $"./scripts/verify-shipping-publish.sh --rid {rid}",
                StringComparison.Ordinal);

            Assert.True(
                ripgrepInstall >= 0,
                $"The native {rid} CI lane runs the fail-closed AOT diagnostic profile without "
                + "installing its ripgrep prerequisite.");
            Assert.True(
                audit >= 0,
                $"The native {rid} CI lane never runs the AOT diagnostic profile, so a first-party "
                + "warning unique to that Windows architecture is hidden by the ordinary shipping "
                + "publish's dependency-warning suppression.");
            Assert.True(
                ripgrepInstall < audit,
                $"The native {rid} CI lane installs ripgrep only after the diagnostic profile "
                + "already needed it.");
            Assert.True(
                audit < publish,
                $"The native {rid} CI lane audits AOT diagnostics only after its shipping publish. "
                + "The diagnostic profile must clear before the product publish can be trusted.");
            Assert.Contains("rg --version", lane.Body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// The longest a job may be allowed to run. A hung test, a notarization that never answers, or a
    /// stuck runner otherwise holds the job for the platform default (six hours), which is a long
    /// time to hold a signing keychain or a scarce macOS runner. The ceiling sits above the slowest
    /// legitimate jobs, the macOS build-test lane and the two Windows test lanes, which were measured
    /// at about two hours on the hosted runners. Their limits are set at about twice that, so a
    /// runner slower than the one measured still finishes.
    /// </summary>
    private const int MaximumJobTimeoutMinutes = 270;

    private const string GuildOperatorNativeTimeoutExpression = "${{ inputs.operator-native-aot && matrix.os == 'windows-latest' && 150 || 90 }}";

    [Fact]
    public void Focused_execution_platform_choice_is_local_and_retains_a_measured_job_budget()
    {
        WorkflowJob[] jobs = ContinuousIntegrationJobs(FindRepositoryRoot()).ToArray();

        foreach (string profile in new[] { "guild-execution", "guild-operator" })
        {
            WorkflowJob focused = Assert.Single(jobs, job => job.Id == profile);

            string expectedTimeout = profile == "guild-operator"
                ? GuildOperatorNativeTimeoutExpression
                : "90";

            Assert.Contains("timeout-minutes: " + expectedTimeout, focused.Body, StringComparison.Ordinal);

            Assert.Contains("inputs.execution-platform", focused.Body, StringComparison.Ordinal);

            Assert.Contains($"run: ./scripts/qualify-{profile}.sh", focused.Body, StringComparison.Ordinal);

            Assert.Contains("fail-fast: false", focused.Body, StringComparison.Ordinal);

            Assert.Contains("if: always()", focused.Body, StringComparison.Ordinal);

            Assert.DoesNotContain("continue-on-error", focused.Body, StringComparison.Ordinal);
        }

        Assert.All(jobs.Where(job => job.Id is not ("guild-execution" or "guild-operator")),
            job => Assert.DoesNotContain("inputs.execution-platform", job.Body, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_job_declares_a_job_level_timeout()
    {
        List<string> offenders = [];

        foreach (string workflow in WorkflowFiles(FindRepositoryRoot()))
        {
            foreach (WorkflowJob job in JobsIn(workflow))
            {
                string[] lines = job.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

                // A job that calls a reusable workflow cannot carry timeout-minutes; the called
                // workflow's own jobs do.
                if (lines.Any(static line => WorkflowIndentOf(line) == 4 && line.Trim().StartsWith("uses:", StringComparison.Ordinal)))
                {
                    continue;
                }

                string? declared = lines
                    .Where(static line => WorkflowIndentOf(line) == 4 && line.Trim().StartsWith("timeout-minutes:", StringComparison.Ordinal))
                    .Select(static line => line.Trim()["timeout-minutes:".Length..].Trim())
                    .FirstOrDefault();

                // These two lanes also run the final Guild execution profile; retain the smaller
                // bound for every other job rather than widening the repository-wide allowance.
                int maximum = Path.GetFileName(workflow) == "ci.yml"
                    && job.Id is "windows-suite" or "windows-arm64-suite" ? 360 : MaximumJobTimeoutMinutes;

                // Accept only this reviewed conditional budget; all other jobs still require literals.
                if (Path.GetFileName(workflow) == "ci.yml"
                    && job.Id == "guild-operator"
                    && declared == GuildOperatorNativeTimeoutExpression)
                {
                    Assert.InRange(90, 1, MaximumJobTimeoutMinutes);

                    Assert.InRange(150, 1, MaximumJobTimeoutMinutes);

                    continue;
                }

                if (declared is null
                    || !int.TryParse(declared, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int minutes)
                    || minutes < 1 || minutes > maximum)
                {
                    offenders.Add($"{Path.GetFileName(workflow)}: {job.Id} (timeout-minutes: {declared ?? "absent"})");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            $"A workflow job exceeds its reviewed job-level timeout (normally {MaximumJobTimeoutMinutes} minutes; the two Windows CI lanes allow 360), "
            + "so a hang holds it for the platform default of six hours:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    private const string ResolvedSdkInput = "sdk-version: ${{ needs.sdk.outputs.version }}";

    /// <summary>
    /// Compiler lanes consume the run's resolved SDK through the shared installer. The paired
    /// native comparison accepts one exact stable SDK for both revisions and both architectures,
    /// validated by that same installer, without allocating a separate resolver runner.
    /// </summary>
    [Fact]
    public void Every_workflow_uses_the_same_resolved_stable_dotnet_sdk()
    {
        string repositoryRoot = FindRepositoryRoot();

        using JsonDocument globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(repositoryRoot, "global.json")));

        JsonElement sdk = globalJson.RootElement.GetProperty("sdk");

        Assert.True(Version.Parse(sdk.GetProperty("version").GetString()!) >= new Version(11, 0, 100));

        Assert.Equal("latestMajor", sdk.GetProperty("rollForward").GetString());

        Assert.False(sdk.GetProperty("allowPrerelease").GetBoolean());

        int setups = 0;

        int pairedSetups = 0;

        foreach (string workflow in WorkflowFiles(repositoryRoot))
        {
            string text = File.ReadAllText(workflow);

            Assert.DoesNotContain("uses: actions/setup-dotnet@", text, StringComparison.Ordinal);

            foreach (WorkflowJob job in JobsIn(workflow))
            {
                if (!job.Body.Contains("uses: ./.github/actions/setup-dotnet", StringComparison.Ordinal))
                {
                    continue;
                }

                if (Path.GetFileName(workflow) == "qualify-windows-native-pair.yml")
                {
                    pairedSetups++;

                    Assert.Equal("qualify", job.Id);

                    Assert.Contains("sdk-version: ${{ inputs.sdk-version }}", job.Body, StringComparison.Ordinal);

                    Assert.Contains("SDK_VERSION: ${{ inputs.sdk-version }}", job.Body, StringComparison.Ordinal);

                    Assert.Contains("--sdk-version \"$env:SDK_VERSION\"", job.Body, StringComparison.Ordinal);

                    Assert.Equal(2, Regex.Matches(text, @"(?m)^      sdk-version:\r?\n(?:        [^\r\n]*\r?\n)*?        required: true$").Count);

                    continue;
                }

                setups++;

                Assert.Contains(ResolvedSdkInput, job.Body, StringComparison.Ordinal);

                Assert.Matches(@"(?m)^    needs:.*\bsdk\b", job.Body);

                Assert.Contains("uses: ./.github/workflows/resolve-dotnet-sdk.yml", text, StringComparison.Ordinal);
            }
        }

        // The final profile reuses the two existing native Windows SDK setups.
        Assert.Equal(18, setups);

        Assert.Equal(1, pairedSetups);

        string action = File.ReadAllText(Path.Combine(repositoryRoot, ".github/actions/setup-dotnet/action.yml"));

        Assert.Contains("dotnet-version: |", action, StringComparison.Ordinal);

        Assert.Contains("${{ steps.runtime.outputs.sdk-version }}", action, StringComparison.Ordinal);

        Assert.Contains("${{ inputs.sdk-version }}", action, StringComparison.Ordinal);

        Assert.Contains("--runtime-sdk-version", action, StringComparison.Ordinal);

        Assert.Contains("--verify-runtimes", action, StringComparison.Ordinal);

        Assert.DoesNotContain("global-json-file:", action, StringComparison.Ordinal);

        Assert.Contains("DOTNET_INSTALL_DIR: ${{ runner.temp }}/arcanum-dotnet", action, StringComparison.Ordinal);

        Assert.Contains("dotnet --version", action, StringComparison.Ordinal);

        Assert.Contains("GITHUB_STEP_SUMMARY", action, StringComparison.Ordinal);

        string resolver = File.ReadAllText(Path.Combine(repositoryRoot, ".github/workflows/resolve-dotnet-sdk.yml"));

        Assert.Contains("python3 scripts/resolve_dotnet_sdk.py", resolver, StringComparison.Ordinal);

        string release = File.ReadAllText(Path.Combine(repositoryRoot, ".github/workflows/release.yml"));

        Assert.Equal(2, Regex.Matches(release, Regex.Escape(ResolvedSdkInput)).Count);
    }

    /// <summary>
    /// Every workflow that publishes a shipping archive audits the detailed Native AOT diagnostics for
    /// the exact RID first. The shipping publish deliberately suppresses dependency summary
    /// diagnostics after that audit has classified them, so a release that skipped the audit would
    /// accept a first-party IL warning that CI's host-RID lane never saw for this RID. Windows already
    /// audited; the macOS release did not. The reusable Windows workflow is also a release entry
    /// point whose package step performs a fresh Native AOT publish, so it audits the same validated
    /// RID first instead of relying on a possibly older pull-request run: its SDK is proven native to
    /// the RID, then ripgrep (which the fail-closed audit needs) is installed, then the audit runs.
    /// </summary>
    [Theory]

    [InlineData("build-windows.yml", "./scripts/verify-aot-il-warnings.sh \"$RID\"", "package-windows.ps1", "Assert the SDK is native to the RID", "python scripts/install_ripgrep.py --rid $env:RID")]

    [InlineData("release-macos-arm64.yml", "./scripts/verify-aot-il-warnings.sh osx-arm64", "build-arcanum.sh", "", "Install ripgrep for the warning-free publish gate")]

    public void Every_release_workflow_audits_aot_diagnostics_before_it_packages(
        string workflowFile,
        string auditInvocation,
        string packagingInvocation,
        string validatedSdkStep,
        string ripgrepInstall)
    {
        string path = Path.Combine(FindRepositoryRoot(), ".github", "workflows", workflowFile);

        WorkflowJob job = Assert.Single(
            JobsIn(path),
            candidate => candidate.Body.Contains(packagingInvocation, StringComparison.Ordinal));

        int audit = job.Body.IndexOf(auditInvocation, StringComparison.Ordinal);

        int packaging = job.Body.IndexOf(packagingInvocation, StringComparison.Ordinal);

        int ripgrep = job.Body.IndexOf(ripgrepInstall, StringComparison.Ordinal);

        Assert.True(audit >= 0, $"{workflowFile} never runs `{auditInvocation}`, so a first-party AOT warning unique to the released RID ships unaudited.");

        Assert.True(audit < packaging, $"{workflowFile} audits Native AOT diagnostics only after packaging has already published.");

        Assert.True(ripgrep >= 0, $"{workflowFile} no longer installs ripgrep (`{ripgrepInstall}`), which the fail-closed audit needs.");

        Assert.True(ripgrep < audit, $"{workflowFile} must install ripgrep before it runs the fail-closed AOT diagnostic profile.");

        if (validatedSdkStep.Length > 0)
        {
            Assert.Contains("rg --version", job.Body, StringComparison.Ordinal);

            int nativeSdk = job.Body.IndexOf(validatedSdkStep, StringComparison.Ordinal);

            Assert.True(nativeSdk >= 0, $"{workflowFile} must validate its SDK architecture (`{validatedSdkStep}`).");

            Assert.True(
                nativeSdk < ripgrep,
                $"{workflowFile} must validate its native SDK before installing ripgrep and running the audit.");
        }

        if (auditInvocation.Contains("$RID", StringComparison.Ordinal))
        {
            Assert.Contains("RID: ${{ inputs.rid }}", job.Body, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Both variables are set in exactly one place — <c>.github/workflows/ci.yml</c> — and dropping
    /// one from a lane costs nothing visible. <c>ARCANUM_REQUIRE_WINDOWS_SUITE</c> is what turns a
    /// lane whose platform-gated tests all skipped into a red build, and
    /// <c>ARCANUM_TEST_OS_CREDENTIAL_STORE</c> is what makes the round trip against the real
    /// Credential Manager execute at all.
    /// </summary>
    /// <remarks>
    /// <c>WindowsCiSurfaceTests</c> pins both, but only from inside a lane that already set the
    /// first: without it every fact in that class returns early and agrees that nothing was
    /// required. So the guard cannot guard its own precondition, and a second Windows lane added
    /// without these two lines would report a confident green having asserted nothing — which is
    /// the exact failure the first variable was introduced to end. This is the assertion from
    /// outside the lane.
    /// </remarks>
    [Theory]

    [InlineData("ARCANUM_REQUIRE_WINDOWS_SUITE")]

    [InlineData("ARCANUM_TEST_OS_CREDENTIAL_STORE")]

    public void Every_windows_test_lane_opts_in_to_the_windows_surface(string variable)
    {
        WorkflowJob[] lanes = ContinuousIntegrationJobs(FindRepositoryRoot())
            .Where(static job => job.RunsOn.StartsWith("windows", StringComparison.Ordinal))
            .Where(static job => job.Body.Contains("dotnet test", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(lanes);

        List<string> offenders = [];

        foreach (WorkflowJob lane in lanes)
        {
            if (!lane.Body.Contains($"{variable}: true", StringComparison.Ordinal))
            {
                offenders.Add($"{lane.Id} (runs-on: {lane.RunsOn})");
            }
        }

        Assert.True(
            offenders.Count == 0,
            $"A Windows CI lane runs the suite without {variable}=true. Every Windows-only test "
            + "guards itself with Skip.IfNot(OperatingSystem.IsWindows(), …), so the lane reports "
            + "green while asserting nothing:"
            + global::System.Environment.NewLine
            + string.Join(global::System.Environment.NewLine, offenders));
    }

    /// <summary>
    /// The runtime identifier a runner label builds for. Only the RID family matters here: the
    /// hosted macOS runners are arm64 and the Linux ones x64, but Windows is genuinely both —
    /// <c>windows-11-arm</c> is a real label this repository runs on, and reading it as
    /// <c>win-x64</c> would check the wrong manifest entry, clearing a lane whose own asset is
    /// missing and denying that the architecture has a lane at all.
    /// </summary>
    private static string RuntimeIdentifierFor(string runsOn) =>
        runsOn switch
        {
            _ when runsOn.StartsWith("windows", StringComparison.Ordinal)
                && runsOn.Contains("arm", StringComparison.Ordinal) => "win-arm64",
            _ when runsOn.StartsWith("windows", StringComparison.Ordinal) => "win-x64",
            _ when runsOn.StartsWith("macos", StringComparison.Ordinal) => "osx-arm64",
            _ => "linux-x64",
        };

    private static IReadOnlyList<string> RuntimeIdentifiersFor(string runsOn) =>
        runsOn == "${{ matrix.rid == 'win-arm64' && 'windows-11-arm' || 'windows-latest' }}"
            ? ["win-arm64", "win-x64"]
            : [RuntimeIdentifierFor(runsOn)];

    [Theory]
    [InlineData("windows-11-arm", "win-arm64")]
    [InlineData("windows-latest", "win-x64")]
    [InlineData("macos-latest", "osx-arm64")]
    [InlineData("${{ inputs.unknown }}", "linux-x64")]
    public void Native_asset_runner_mapping_keeps_unknown_expressions_fail_closed(string label, string expectedRid)
    {
        Assert.Equal([expectedRid], RuntimeIdentifiersFor(label));
    }

    [Fact]
    public void Paired_windows_runner_mapping_requires_both_native_assets()
    {
        Assert.Equal(
            ["win-arm64", "win-x64"],
            RuntimeIdentifiersFor("${{ matrix.rid == 'win-arm64' && 'windows-11-arm' || 'windows-latest' }}"));
    }

    /// <summary>
    /// Every runtime identifier the hermetic manifest declares, which is the authority on what the
    /// project ships.
    /// </summary>
    private static IReadOnlyList<string> ShippingRuntimeIdentifiers(string repositoryRoot)
    {
        using JsonDocument manifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(
                repositoryRoot,
                "src",
                "RetroDownfall.Arcanum.NativeSqlCipher",
                "native-source-manifest.json")));

        List<string> rids = [];

        foreach (JsonElement asset in manifest.RootElement.GetProperty("assets").EnumerateArray())
        {
            rids.Add(asset.GetProperty("rid").GetString()!);
        }

        Assert.NotEmpty(rids);

        return rids;
    }

    private static bool HasVerifiedNativeSqlCipherAsset(string repositoryRoot, string rid)
    {
        string packageRoot = Path.Combine(
            repositoryRoot,
            "src",
            "RetroDownfall.Arcanum.NativeSqlCipher");

        using JsonDocument manifest = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(packageRoot, "native-source-manifest.json")));

        foreach (JsonElement asset in manifest.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("rid").GetString() != rid)
            {
                continue;
            }

            return asset.GetProperty("status").GetString() == "verified"
                && File.Exists(FullPath(packageRoot, asset.GetProperty("path").GetString()!));
        }

        return false;
    }

    /// <summary>
    /// The one step that runs the Covenant release gate, and the artifact it has to leave behind.
    /// </summary>
    /// <remarks>
    /// Nothing else pins this step. The benchmark project is deliberately outside the solution so the
    /// every-test-project rule does not demand a <c>dotnet test</c> line for a console host, and that
    /// removes the only other way the lane could be held in place: the manifest tests parse the
    /// workload off disk and survive this step's deletion intact. Deleting the run line, or dropping
    /// <c>--gate</c> from it, would leave a repository that measures nothing and reports success.
    /// </remarks>
    [Fact]
    public void Ci_runs_the_covenant_benchmark_gate_and_keeps_the_run_it_measured()
    {
        string repositoryRoot = FindRepositoryRoot();

        Assert.True(
            File.Exists(Path.Combine(repositoryRoot, "scripts", "benchmark-covenant.sh")),
            "The Covenant benchmark script is missing, so the gate step in ci.yml cannot run.");

        Assert.True(
            File.Exists(FullPath(
                repositoryRoot,
                "tests/RetroDownfall.Arcanum.Covenant.Benchmarks/RetroDownfall.Arcanum.Covenant.Benchmarks.csproj")),
            "The Covenant benchmark host is missing, so the gate step in ci.yml cannot publish it.");

        IReadOnlyList<WorkflowJob> jobs = JobsIn(
            Path.Combine(repositoryRoot, ".github", "workflows", "ci.yml"));

        WorkflowJob gate = Assert.Single(
            jobs,
            static job => job.Body.Contains("benchmark-covenant.sh", StringComparison.Ordinal));

        Assert.Contains("./scripts/benchmark-covenant.sh --gate", gate.Body, StringComparison.Ordinal);

        // Recorded as well as gated. Without the run JSON the lane produces no fingerprint for a
        // release checklist to match and no observed distribution to justify the ceilings' headroom
        // against, so the comparative half of the gate never executes outside a hand run.
        Assert.Contains("--record covenant-benchmark-run.json", gate.Body, StringComparison.Ordinal);

        Assert.Contains("actions/upload-artifact", gate.Body, StringComparison.Ordinal);

        Assert.Contains("path: covenant-benchmark-run.json", gate.Body, StringComparison.Ordinal);

        Assert.Contains("retention-days:", gate.Body, StringComparison.Ordinal);

        // The gate step exits 1 on a ceiling breach, and the breaching run is the one whose observed
        // distribution most needs reading. A step with no condition defaults to `if: success()`, so
        // the artifact would be dropped on exactly the run that justified collecting it. Matched at
        // step-key indentation rather than as a bare substring, because the prose above the step in
        // ci.yml names the condition and would otherwise satisfy this on its own.
        Assert.Contains(
            $"{System.Environment.NewLine}        if: always(){System.Environment.NewLine}",
            gate.Body,
            StringComparison.Ordinal);

        // Documentation-only qualification does not execute native benchmarks. The exact scope
        // condition is the only reviewed exception; arbitrary job conditions still fail this pin.
        Assert.True(
            IsFullQualificationOnly(gate),
            "The Covenant benchmark lane must run for every full-qualification change.");
    }

    private static bool IsFullQualificationOnly(WorkflowJob job) =>
        job.IsConditional && Regex.IsMatch(job.Body,
            @"(?m)^    if: needs\.scope\.outputs\.full == 'true'(?: && inputs\.qualification != '(?:guild-memory|guild-budget|guild-workspace|guild-execution|guild-operator|guild-a2a|guild-final)')*\r?$");

    private static IReadOnlyList<string> WorkflowFiles(string repositoryRoot)
    {
        string directory = Path.Combine(repositoryRoot, ".github", "workflows");

        string[] files = Directory.GetFiles(directory, "*.yml");

        Assert.NotEmpty(files);

        return files;
    }

    private static IReadOnlyList<WorkflowJob> ContinuousIntegrationJobs(string repositoryRoot) =>
        JobsIn(Path.Combine(repositoryRoot, ".github", "workflows", "ci.yml"));

    /// <summary>
    /// Splits a workflow file into its jobs. Job keys are the only two-space-indented mapping keys
    /// under <c>jobs:</c>, and <c>runs-on:</c>/<c>if:</c> at four spaces are the only job-level
    /// occurrences of those keys, so the shape can be read without a YAML parser.
    /// </summary>
    private static IReadOnlyList<WorkflowJob> JobsIn(string workflowPath)
    {
        string[] lines = File.ReadAllLines(workflowPath);

        List<WorkflowJob> jobs = [];

        string? id = null;

        string runsOn = string.Empty;

        bool conditional = false;

        StringBuilder body = new();

        bool insideJobs = false;

        foreach (string line in lines)
        {
            string trimmed = line.Trim();

            if (!insideJobs)
            {
                insideJobs = line.StartsWith("jobs:", StringComparison.Ordinal);

                continue;
            }

            if (WorkflowIndentOf(line) == 2
                && !trimmed.StartsWith('#')
                && trimmed.EndsWith(':'))
            {
                if (id is not null)
                {
                    jobs.Add(new WorkflowJob(id, runsOn, conditional, body.ToString()));
                }

                id = trimmed[..^1];

                runsOn = string.Empty;

                conditional = false;

                body.Clear();

                continue;
            }

            if (id is null)
            {
                continue;
            }

            body.AppendLine(line);

            if (WorkflowIndentOf(line) != 4)
            {
                continue;
            }

            if (trimmed.StartsWith("runs-on:", StringComparison.Ordinal))
            {
                runsOn = trimmed["runs-on:".Length..].Trim();
            }

            if (trimmed.StartsWith("if:", StringComparison.Ordinal))
            {
                conditional = true;
            }
        }

        if (id is not null)
        {
            jobs.Add(new WorkflowJob(id, runsOn, conditional, body.ToString()));
        }

        Assert.NotEmpty(jobs);

        return jobs;
    }

    private static int WorkflowIndentOf(string line)
    {
        int indent = 0;

        while (indent < line.Length && line[indent] == ' ')
        {
            indent++;
        }

        return indent;
    }

    [Theory]

    [InlineData("src/RetroDownfall.TheForge.Core/RetroDownfall.TheForge.Core.csproj")]

    [InlineData("src/RetroDownfall.TheForge.Ux/RetroDownfall.TheForge.Ux.csproj")]

    [InlineData("src/RetroDownfall.Compendium.Ux/RetroDownfall.Compendium.Ux.csproj")]

    [InlineData("src/RetroDownfall.Arcanum.Cli/RetroDownfall.Arcanum.Cli.csproj")]

    // Not shipped, but in the same position: the benchmark host is outside the solution, so no
    // build of RetroDownfall.Arcanum.slnx and no dotnet test compiles it. Without a step that names
    // it, a change to a Covenant service that broke the host merges green and surfaces only when
    // somebody reaches for the gate to qualify a release.
    [InlineData("tests/RetroDownfall.Arcanum.Covenant.Benchmarks/RetroDownfall.Arcanum.Covenant.Benchmarks.csproj")]

    public void Ci_compiles_every_project_the_release_workflows_ship(string relativeProjectPath)
    {
        string repositoryRoot = FindRepositoryRoot();

        IReadOnlySet<string> compiled = CompiledProjectClosure(repositoryRoot);

        string expected = FullPath(repositoryRoot, relativeProjectPath);

        Assert.True(
            compiled.Contains(expected),
            $"{relativeProjectPath} is shipped by the release workflows but is never compiled by "
            + ".github/workflows/ci.yml, so a compile break in it merges green.");
    }

    /// <summary>
    /// The inverse of the rule that stood here until the operator asked for it. CI used to run on
    /// every push to main, and this test refused any change that left an integration branch ungated.
    /// Push-triggering is now off by choice, so the rule that replaces it pins the choice rather than
    /// the old guarantee -- an unpinned trigger drifts back silently, and a policy nobody wrote down
    /// gets "restored" by the next person who reads a red lane as a mistake.
    /// </summary>
    /// <remarks>
    /// What was given up is real and is named here so it is not rediscovered: a direct push to main
    /// runs no gate, so coverage, the Windows suite and the AOT IL closure analysis are only as
    /// current as the last dispatch or the last pull request. Restoring the trigger means restoring
    /// this test's opposite as well.
    /// </remarks>
    [Fact]
    public void Ci_runs_on_demand_and_on_pull_requests_and_not_on_a_push()
    {
        IReadOnlySet<string> triggers = TopLevelTriggers(FindRepositoryRoot());

        Assert.True(
            triggers.Contains("workflow_dispatch"),
            "CI is dispatch-only by design, so losing workflow_dispatch leaves no way to run it at "
            + $"all: .github/workflows/ci.yml declares [{string.Join(", ", triggers)}].");

        Assert.True(
            triggers.Contains("pull_request"),
            "A pull request is the one automatic gate left: .github/workflows/ci.yml declares "
            + $"[{string.Join(", ", triggers)}].");

        Assert.False(
            triggers.Contains("push"),
            "ci.yml has regained an on.push trigger. That is a policy change, not a fix -- the "
            + "operator turned it off on purpose. Restore it deliberately, and replace this "
            + "assertion with the branch-coverage rule it displaced.");
    }

    /// <summary>
    /// A job's <c>if:</c> can gate it on <c>github.event_name == '&lt;event&gt;'</c>, and that can
    /// only ever be true if ci.yml's own <c>on:</c> block declares <c>&lt;event&gt;</c> as a
    /// trigger. The dead <c>shippable-change</c>/<c>beta</c> pair this repository once shipped is
    /// exactly this shape: it named <c>push</c>, ci.yml declared none, and the job could never run
    /// -- while still compiling, still reviewing green, and still being named by a doc that
    /// promised it worked.
    /// </summary>
    [Fact]
    public void No_ci_job_is_gated_on_an_event_the_workflow_never_receives()
    {
        string repositoryRoot = FindRepositoryRoot();

        IReadOnlySet<string> triggers = TopLevelTriggers(repositoryRoot);

        IReadOnlyList<WorkflowJob> jobs = ContinuousIntegrationJobs(repositoryRoot);

        foreach (WorkflowJob job in jobs)
        {
            string? requiredEvent = RequiredEventName(job.Body);

            if (requiredEvent is null)
            {
                continue;
            }

            Assert.True(
                triggers.Contains(requiredEvent),
                $"{job.Id}'s if: condition requires github.event_name == '{requiredEvent}', but "
                + $"ci.yml's on: block declares only [{string.Join(", ", triggers)}] -- this job "
                + "can never run.");
        }
    }

    /// <summary>
    /// The event name inside a <c>github.event_name == '...'</c> comparison in a job's body, or
    /// <c>null</c> when the body names none.
    /// </summary>
    private static string? RequiredEventName(string jobBody)
    {
        const string marker = "github.event_name == '";

        int start = jobBody.IndexOf(marker, StringComparison.Ordinal);

        if (start < 0)
        {
            return null;
        }

        start += marker.Length;

        int end = jobBody.IndexOf('\'', start);

        return end < 0 ? null : jobBody[start..end];
    }

    [Theory]

    [InlineData(
        "python3 -m unittest discover -s scripts/tests -p 'test_*.py'",
        "the C# blank-line formatter regression suite")]

    [InlineData(
        "scripts/align_csharp_blanklines.py --repo . --check",
        "the C# blank-line formatter the repository ships")]

    [InlineData(
        "shellcheck -x -P SCRIPTDIR",
        "shellcheck over every packaging and gate script")]

    public void Ci_enforces_the_formatting_and_shell_validation_tools_the_repository_ships(
        string invocation,
        string description)
    {
        string workflow = WorkflowText(FindRepositoryRoot());

        Assert.True(
            workflow.Contains(invocation, StringComparison.Ordinal),
            $"ci.yml never invokes {description} (`{invocation}`), so the repository ships a "
            + "checker no lane runs and violations accumulate unnoticed.");
    }

    /// <summary>
    /// Dependabot watches for updates per package-ecosystem entry in .github/dependabot.yml.
    /// github-actions was the only ecosystem ever declared there, so NuGet packages got no
    /// automated update PRs at all; Api.csproj's hand-pinned Microsoft.OpenApi
    /// (GHSA-v5pm-xwqc-g5wc) is the transitive advisory that already had to be found without one.
    /// </summary>
    [Theory]

    [InlineData("github-actions")]

    [InlineData("nuget")]

    public void Dependabot_watches_every_ecosystem_the_repository_uses(string ecosystem)
    {
        string repositoryRoot = FindRepositoryRoot();

        string dependabotPath = Path.Combine(repositoryRoot, ".github", "dependabot.yml");

        Assert.True(File.Exists(dependabotPath), "No .github/dependabot.yml found.");

        string text = File.ReadAllText(dependabotPath);

        Assert.True(
            text.Contains($"package-ecosystem: {ecosystem}", StringComparison.Ordinal),
            $".github/dependabot.yml declares no \"{ecosystem}\" package-ecosystem entry, so that "
            + "ecosystem gets no automated update PRs.");
    }

    /// <summary>
    /// The keys directly under <c>on:</c>. Two spaces of indent and a trailing colon, which is the
    /// shape every trigger in this file uses; a comment line or a nested key is deeper and a
    /// top-level section such as <c>jobs:</c> has no leading space at all.
    /// </summary>
    private static IReadOnlySet<string> TopLevelTriggers(string repositoryRoot)
    {
        string[] lines = WorkflowLines(repositoryRoot);

        int on = Array.FindIndex(lines, line => line == "on:");

        Assert.True(on >= 0, "ci.yml has no top-level on: block.");

        HashSet<string> triggers = new(StringComparer.Ordinal);

        for (int index = on + 1; index < lines.Length; index++)
        {
            string line = lines[index];

            if (line.Length == 0)
            {
                continue;
            }

            // A line with no leading space has left the on: block entirely.
            if (!line.StartsWith(" ", StringComparison.Ordinal))
            {
                break;
            }

            string trimmed = line.Trim();

            // Comments carry the rationale for what is absent, so they sit inside this block and
            // must not be read as triggers -- including the commented-out push: this file keeps as
            // the restoration recipe.
            if (trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith("  ", StringComparison.Ordinal)
                && !line.StartsWith("   ", StringComparison.Ordinal)
                && trimmed.EndsWith(":", StringComparison.Ordinal))
            {
                _ = triggers.Add(trimmed[..^1]);
            }
        }

        return triggers;
    }

    private static string[] WorkflowLines(string repositoryRoot) =>
        WorkflowText(repositoryRoot).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static string WorkflowText(string repositoryRoot) =>
        File.ReadAllText(Path.Combine(repositoryRoot, ".github", "workflows", "ci.yml"));

    private static IReadOnlySet<string> CompiledProjectClosure(string repositoryRoot)
    {
        string workflow = WorkflowText(repositoryRoot);

        HashSet<string> closure = new(StringComparer.Ordinal);

        Queue<string> pending = new();

        foreach (string token in workflow.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!token.EndsWith(".csproj", StringComparison.Ordinal))
            {
                continue;
            }

            string projectPath = FullPath(repositoryRoot, token);

            if (File.Exists(projectPath) && closure.Add(projectPath))
            {
                pending.Enqueue(projectPath);
            }
        }

        Assert.NotEmpty(closure);

        while (pending.Count > 0)
        {
            string projectPath = pending.Dequeue();

            string projectDirectory = Path.GetDirectoryName(projectPath)!;

            foreach (XElement element in XDocument.Load(projectPath).Descendants("ProjectReference"))
            {
                string? include = element.Attribute("Include")?.Value;

                if (include is null)
                {
                    continue;
                }

                string referencePath = FullPath(projectDirectory, include);

                if (File.Exists(referencePath) && closure.Add(referencePath))
                {
                    pending.Enqueue(referencePath);
                }
            }
        }

        return closure;
    }

    private static string FullPath(string baseDirectory, string relativePath) =>
        Path.GetFullPath(
            Path.Combine(
                baseDirectory,
                relativePath.Replace('\\', Path.DirectorySeparatorChar)
                    .Replace('/', Path.DirectorySeparatorChar)));

    private static string FindRepositoryRoot() =>
        global::RetroDownfall.Arcanum.Tests.Support.TestRepositoryPaths.RepositoryRoot();
}
