namespace RetroDownfall.Arcanum.Infrastructure.Data.Schema;

/// <summary>
/// The three shipped version chains, built once from the catalog.
/// </summary>
/// <remarks>
/// Core is at version 45 and declares forty-four steps, Covenant canonical is at version 7 and declares six,
/// and the Covenant accelerator is still at version 1 and declares none. A tier that never left version 1
/// keeps the cheapest state there is - the loader, the planner's evolve arm, the installer's step arm,
/// and the backfill driver all run in production and find nothing to do - and a tier that has left it
/// pays for each step exactly once per installation.
///
/// <para>Authoring a version step means three edits in one change: the statement files under the
/// tier's <c>Transitions/V&lt;n&gt;/</c> folder, the tier's version constant here, and the pin for
/// the version the step leaves. The pin must be copied from the tier's <i>currently published</i>
/// fingerprint before any object file is edited, because nothing can recompute it afterwards.</para>
///
/// <para>The pins for Core versions 1–5 and every Covenant pin were taken with
/// <see cref="GrimoireSchemaCatalog.ComputeRawSourceFingerprint"/>, which is what those installations
/// recorded. Core moved its published value to the normalized computation at version 6, so the pin for
/// the step leaving version 6 is normalized too. A tier always pins the exact computation its source
/// version published; choosing the other one would refuse every installation at that version.</para>
/// </remarks>
internal static class GrimoireSchemaVersionChains
{
    /// <summary>The version of the durable schema this binary declares.</summary>
    /// <remarks>
    /// Version 2 gave <c>saga_memories</c> an explicit scope classification and <c>lexicon_entries</c> an
    /// optional Campaign scope, so cross-session recall follows the work rather than the installation.
    ///
    /// <para>Version 3 added the Annals: durable memory now records what it claimed, who asserted it,
    /// when that was true, when Arcanum came to hold it, and which earlier claims it rests on.</para>
    ///
    /// <para>Version 4 gave <c>saga_memories</c> two nullable lifecycle columns, <c>RetiredAtUtc</c> and
    /// <c>PinnedAtUtc</c>, and added <c>saga_retirement_suppressions</c> and <c>saga_suppression_key</c>:
    /// the storage an operator's curation verbs need to retire or pin a memory, and to keep a retired
    /// memory from being re-extracted. The step declares no sweep: both columns are nullable and both
    /// tables start empty, so there is no existing row for one to classify.</para>
    ///
    /// <para>Version 5 settles every stored identity on one spelling, so a comparison can be an exact
    /// indexed equality again. Its sweep counts each identity column it governs before it touches one
    /// and records what it found, which is what tells an installation that already held the canonical
    /// form apart from one that did not. What it repairs is narrower than what it counts, and the sweep
    /// is where that boundary is drawn rather than here: an identity a row is known by cannot be moved
    /// in place at all, because the tables depending on a Session identity refuse the write by trigger.
    /// It also installs the write-time guards that keep the form once it is settled: one
    /// <c>BEFORE INSERT</c> per governed identity column, and one <c>BEFORE UPDATE OF</c> that column
    /// wherever the table does not already refuse every update.</para>
    ///
    /// <para>Version 6 is the step the tier's published fingerprint changes under, and it carries three
    /// unrelated pieces of work that all need one. It settles <c>LongRunningOperations</c>' three
    /// reference columns on the spelling their store now writes, so a column cannot hold two eras of
    /// rendering; it adds the expression indexes the retention sweep's normalized identity predicates
    /// need, since SQLite cannot answer <c>lower(replace(col, '-', ''))</c> from an ordinary column
    /// index and every one of those predicates was a full scan; and it gives
    /// <c>workspace_file_chunks</c> a <c>FileLength</c> column, because mtime equality alone cannot
    /// tell a rewritten file from an unchanged one when a filesystem hands back the timestamp it
    /// started with.</para>
    ///
    /// <para>Version 7 gives each Saga extraction watermark the exact Grimoire entry sequence it has
    /// committed and records each new native assistant finalization's extraction frontier on its
    /// durable replay guard. Its bounded sweep pages through each timestamp-only inherited watermark's
    /// Entries in sequence order and journals the last proven sequence between transactions. The first
    /// timestamp after the watermark ends that conservative prefix, so non-monotonic timestamps can
    /// cause replay but never skip an unpaid entry. Inherited finalization guards keep a null frontier
    /// because a later turn may already have made their original boundary impossible to reconstruct
    /// safely.</para>
    ///
    /// <para>Version 8 aligns <c>Sessions.TotalCostUsd</c> with EF's exact decimal TEXT mapping. The
    /// former NUMERIC affinity coerced provider decimal strings through SQLite REAL arithmetic and
    /// discarded significant digits. The atomic step renames the old column, adds the TEXT replacement,
    /// copies every inherited value, and drops the legacy column without rebuilding or detaching any
    /// Session-owned foreign key.</para>
    ///
    /// <para>Version 9 gives every persisted instant one fixed-width UTC <c>Z</c> spelling and moves
    /// every authoritative USD amount away from SQLite numeric affinity into exact decimal TEXT.
    /// Its managed, bounded sweep prevalidates each page and temporarily removes only the current
    /// table's update triggers inside the same transaction as the repairs, so immutable ledgers keep
    /// their guards across success, cancellation, failure, and restart. Version 10 adds the private
    /// durable claim that makes batch accounting recovery and artifact cleanup crash-resumable
    /// without exposing a nonstandard batch status.</para>
    ///
    /// <para>Version 11 adds Lexicon retirement, pinning, and a curation generation, distinguishes
    /// legacy and snapshot Annals hashes, and preserves content-free attachment coordinates by
    /// Annals version. Its atomic step replaces every Lexicon FTS trigger and rebuilds the search
    /// projection from active rows alone.</para>
    ///
    /// <para>Version 12 adds the Annals review queue: one review event per head change, recorded by
    /// triggers on <c>annal_heads</c>, with decision receipts and per-scope review markers. Its bounded
    /// sweep records an event for every head that already existed, so the queue starts with the
    /// installation's current memories rather than only the ones written after the upgrade.</para>
    ///
    /// <para>Version 13 adds erasure evidence: content-free erasure fingerprints, erasure receipts with
    /// their subject digests, and a guard that lets a receipt only clear its WAL checkpoint reason and
    /// become Verified once no reason remains. It also indexes the disclosure subjects whose receipts
    /// have not been folded yet, turns on FTS5 secure delete for <c>lexicon_fts</c>, and merges that
    /// index once so tokens left by earlier deletes are gone. The step declares no sweep: every new
    /// table starts empty, and the index, the setting and the merge all complete inside the step's own
    /// transaction.</para>
    ///
    /// <para>Version 14 adds three expression indexes in the normalized shape a Session delete compares
    /// with, <c>lower(replace(SessionId, '-', ''))</c>, on <c>attachment_memory_consultations</c>,
    /// <c>saga_extraction_watermarks</c> and <c>SessionContextPins</c>, so those deletes and their
    /// post-commit counts search rather than scan. The step declares no sweep: an index is built inside
    /// the step's own transaction.</para>
    ///
    /// <para>Version 15 settles the file identities on the canonical uppercase dashed spelling the rest of the
    /// schema holds. <c>UploadedFiles.Id</c> and the three file roles a batch names, <c>InputFileId</c>,
    /// <c>OutputFileId</c> and <c>ErrorFileId</c>, were written in lowercase dashed form while every lookup
    /// wrapped the column in <c>lower(replace(col, '-', ''))</c>, so deleting an uploaded file and checking
    /// whether a batch still named it scanned both tables. The step rewrites any non-canonical value in
    /// place, in the statement's own transaction, and indexes the three batch columns twice: once on the canonical
    /// text the repositories compare, and once on the <c>lower(replace(col, '-', ''))</c> expression the retention
    /// sweep compares so it can stay correct for any spelling without scanning every batch. It also adds
    /// <c>IX_InferenceRuns_SessionId_Norm</c>, the expression index the retention sweep's
    /// <c>lower(replace(SessionId, '-', ''))</c> comparisons against the run ledger need; that column keeps its
    /// dash-free spelling, so no value is rewritten. Last, it adds <c>ux_tapestry_generations_complete_scope</c>, the
    /// partial unique index that makes the Tapestry's one-Complete-generation-per-scope invariant the schema's rather
    /// than the publishing statement's alone; one statement first supersedes every Complete generation of a scope but
    /// the newest, so the index can be built over a pair the old switch left behind. It also adds
    /// <c>tapestry_leaf_hashes</c>, the per-leaf content hashes the Tapestry's sweep fingerprints a scope from
    /// without reading its text, with one insert, one update and one delete trigger on each of
    /// <c>workspace_file_chunks</c>, <c>session_attachment_chunks</c> and <c>Entries</c> that drop a leaf's hash
    /// whenever its source row is inserted, rewritten or deleted. The table starts empty and is filled by the
    /// Tapestry on first use, one scope at a time, so the step needs no backfill. It declares no sweep:
    /// the two file tables are small relative to the Entries family, no trigger or foreign key names either file
    /// column, the rewrite is one statement per column, the Tapestry repair is one statement over a derived table,
    /// the new table and its triggers are plain DDL over nothing, and an index is built inside the step's own
    /// transaction.</para>
    /// <para>Version 16 adds immutable Campaign publications, native Session contribution cursors,
    /// exact source manifests and request-bound maintenance checkpoints. Its bounded sweep proves
    /// inherited fork prefixes by deterministic copied Entry identity and excludes the entire legacy
    /// transcript when that proof is unavailable. It extends only the artifact-kind ledger domain;
    /// every prior label and maintenance step retains its existing representation.</para>
    /// <para>Version 17 adds immutable, request-bound Long Rest transformation receipts and exact-version
    /// Saga suppression links. Every table starts empty; existing subjects and claims are unchanged.</para>
    /// <para>Version 20 adds bounded exact Saga-use coordinates beside native successful assistant
    /// finalizations. Existing replies receive no exposure history or usefulness credit.</para>
    /// <para>Version 21 stores immutable retention snapshots as operation-owned bounded chunks.</para>
    /// <para>Version 22 indexes reservation status so outstanding-budget reads search current
    /// reservations and unresolved paid work without scanning settled history.</para>
    /// <para>Version 23 indexes normalized retention identities and accounting relationships without
    /// rewriting their accepted spellings or changing deletion authority.</para>
    /// <para>Version 24 indexes Campaign continuity Session and output-artifact dependencies without
    /// changing source manifests, checkpoints, or their cascade relationships.</para>
    /// <para>Version 34 excludes RTF document chunks from the Tapestry revision corpus, like the
    /// other registered comprehension formats. It replaces the four attachment revision triggers
    /// without changing source rows or inherited conservative revision counters.</para>
    /// <para>Version 35 retires the five obsolete vector mirrors under a quiescent admission barrier.
    /// It preserves durable BLOB embeddings and refuses virtual or unexpected mirror shapes that
    /// cannot be safely removed without their original implementation.</para>
    /// <para>Version 36 adds a standalone covering index for current attachment retrieval scope,
    /// keeping the candidate selection a scope seek before managed cosine scoring.</para>
    /// <para>Version 37 adds disposable int8 embedding companions and authoritative-update invalidation.
    /// Existing rows remain searchable while ordinary background work fills missing companions.</para>
    /// <para>Version 39 adds a content-free sensitivity mutation clock. Bounded readers invalidate
    /// staged decisions after any label insertion or deletion without coupling Core writes to an
    /// optional capability. Existing labels remain unchanged.</para>
    /// <para>Version 41 adds content-free invocation evidence scoped to the Session and assistant entry.
    /// Existing transcript rows and tool result receipts keep their identities.</para>
    /// <para>Version 43 records whether a Campaign root requires an on-disk marker. Inherited registrations
    /// retain the marker requirement. Ordinary registration can prove identity without creating a marker.</para>
    /// <para>Version 44 adds ordered work message receipts and inbox ownership.</para>
    /// </remarks>
    internal const int CoreSchemaVersion = 45;

    internal const string Core44SourceFingerprint = "5E12F5B282DF73204C909D04D5AA59255122E79F62D6074AD1BED3AA0D221903";

    internal const string Core42SourceFingerprint = "78B3D2DE1344F8B54BA335B429FBA7C3BD0048DF37918EBF14D1FB3DCCEDDF3B";

    internal const string Core43SourceFingerprint = "DEBAD9D4C78A4607138C99057DE0389F9FECEDC1CAA9F60673AFB4C2DF0060DC";

    internal const int GuildCanonicalSchemaVersion = 19;

    /// <summary>The version of Covenant's authoritative tables this binary declares.</summary>
    /// <remarks>
    /// Version 2 added the curation substrate: which scoped lane heads an operator has pinned against
    /// agent authorship, and which Global keys a Campaign has masked. Version 3 rebuilt
    /// <c>covenant_versions</c> so new AgentApproved retirements can carry no Ward receipt while every
    /// historical Ward-backed tuple remains unchanged. Version 4 canonicalizes the authoritative
    /// Covenant tier's inherited instant text under its own failure domain.
    ///
    /// <para>Version 5 adds the Covenant review queue: one review event per head change, recorded by
    /// triggers on <c>covenant_heads</c>, with decision receipts and per-scope review markers. Its bounded
    /// sweep records an event for every head that already existed.</para>
    ///
    /// <para>Version 6 prepares the tier for erasing one entry. It gives <c>covenant_key_epochs</c> a
    /// fixed binding epoch, <c>IncarnationEpoch</c>, which every existing key row takes from its current
    /// <c>KeyEpoch</c> so live curation stays live, and which a key row created afterwards starts at 0; a
    /// guard makes it immutable. It gives <c>covenant_mutation_receipts</c> the entry each receipt
    /// resolved, with an index. It purges the curation a pre-fix family reset left behind: rows at a
    /// nonzero epoch whose key has no epoch row. It admits the entry-erasure authorization in the delete
    /// guards on an entry's closure and on the search outbox, and adds delete guards to
    /// <c>covenant_key_epochs</c> and <c>covenant_curation_heads</c>. The step declares no sweep: the
    /// backfill and the purge are single statements inside the step's own transaction.</para>
    /// <para>Version 7 adds normalized ownership expression indexes for entry erasure. Historical
    /// restored GUID spellings retain their matching semantics while versions, mutation receipts,
    /// provenance and review companions seek their owner indexes during every destructive proof.
    /// No row or receipt is rewritten.</para>
    /// </remarks>
    internal const int CovenantCanonicalSchemaVersion = 7;

    /// <summary>The version of Covenant's inspection index this binary declares.</summary>
    internal const int CovenantAcceleratorSchemaVersion = 1;

    /// <summary>
    /// The source-definition fingerprint each tier's head tree published at the version a step
    /// leaves, keyed by the tier and the version that step targets.
    /// </summary>
    private static readonly IReadOnlyDictionary<(GrimoireSchemaTransactionTier Tier, int ToVersion), string> SourcePins =
        new Dictionary<(GrimoireSchemaTransactionTier, int), string>
        {
            [(GrimoireSchemaTransactionTier.GuildCanonical, 14)] = "F1DD512E29EBC9B33C593554BBA76758A2A54BF6847A867D136F4F2BDB1D70E3",
            [(GrimoireSchemaTransactionTier.GuildCanonical, 15)] = "2BAEFEDC2AB7E091CAAE2A4C0C6279B476A4272AC7C4D69E700E7A2109D73C75",
            [(GrimoireSchemaTransactionTier.GuildCanonical, 17)] = "CCD0B587F7913F2F0652E88EFDAC17128F556C6CB6ADA704E24CE0BEE9E10944",
            [(GrimoireSchemaTransactionTier.GuildCanonical, 18)] = "A94F9C12CDF3F72EAD2FC41AF203450F80CB7D291CDCB9B27E2ACDEA5E498A79",
            [(GrimoireSchemaTransactionTier.GuildCanonical, 19)] = "7486A11B079D6EED6AFA60FA991DA831CD356EBACC015692260AA519FE91AE4D",
            [(GrimoireSchemaTransactionTier.GuildCanonical, 16)] = "5C1884F4BC7445F8F389C6AC71809AF87F13855442F35B683A37099687D3519C",

            // Published V12 source identity, frozen before distribution and ledger objects.
            [(GrimoireSchemaTransactionTier.GuildCanonical, 13)] = "7985F86162BEAAAB33EC0656BF4E39801AF4CBD78F6680D08E3DF87723B4C5F3",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 12)] = "977A3344A83FFBCCCB78A12D9224FE2AE3733AC89CF43139FE85760C89434623",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 11)] = "9F8587073763E954B95A2F8772370D86BFC10843193A654937C9B34B617CC2DE",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 10)] = "D08C0850320EA982D75496C05A873C00F96DF54E9993F092E8959D19172FE796",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 9)] = "3DD0FE6EC88B44D5F4AE0395D082281E74155CB429E4B3B53A9D6AE147CC9432",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 8)] = "C741B15E5F818DAC619F5D94EC1B1E59D9E4229209739388CE2BA43C7464BE20",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 7)] = "F279AFB9498980F2978EA34BAB37FEA66AB1911F48A1C0CC4CA54648B5E077AC",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 6)] = "04BE1E40E126642B0C235CB3FDF96A09A2C78B79B454E3CF389BFB8B19AF77C2",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 5)] = "F8E37B0D79D43F4A93276C21A3297F509DBB75306B9DC75656219C1EF4379918",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 4)] = "5677AA74FED96EBA350F73C94A5739C52661DC2D26BDD882CC84A7BF7B2A5FA8",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 3)] = "816961C80560CD3A36EB64111D1F19240A3B781516180E9A2609A8CA919F501F",

            [(GrimoireSchemaTransactionTier.GuildCanonical, 2)] = "A2D7615924865817A560C42D3B65016159D4084B6DB5AAAD4617C6A8DAFAE7B4",

            // Read out of the Core head tree immediately before saga_memories.sql and
            // lexicon_entries.sql were edited for version 2. Nothing can recompute it: the tree that
            // produced it no longer exists. A test reconstructs that tree from those files' frozen
            // version-1 text and hashes it, so a wrong value here fails there rather than against every
            // operator's version-1 installation.
            [(GrimoireSchemaTransactionTier.Core, 2)] =
                "8B61C1EB09EC018B7477D56A475E13BCD67ADFA47B45D64BC05CE2C9D5D36EFA",

            // Read out of the Core head tree immediately before the Annals objects were added. Nothing
            // can recompute it either. CoreSchemaVersionTwoFixture reconstructs that tree by removing
            // the Annals objects from the shipped list and a test hashes it, so a wrong value here fails
            // there rather than against every operator's version-2 installation.
            [(GrimoireSchemaTransactionTier.Core, 3)] =
                "CEFA40F472EB4815F13B257327F8FA78C00B6F671C78DCAB89E4A38B40646F2C",

            // Read out of the Core head tree immediately before saga_memories.sql gained its lifecycle
            // columns and the two suppression objects were added. Nothing can recompute it either.
            // CoreSchemaVersionThreeFixture reconstructs that tree and a test hashes it, so a wrong
            // value here fails there rather than against every operator's version-3 installation.
            [(GrimoireSchemaTransactionTier.Core, 4)] =
                "2CC5BB384111470F86668C4928B54306C7B8F7DCFDBBB152DF9F7C0CF162CC2F",

            // Read out of the Core head tree immediately before the first identity guard trigger was
            // added. Nothing can recompute it either. CoreSchemaVersionFourFixture reconstructs that
            // tree and a test hashes it, so a wrong value here fails there rather than against every
            // operator's version-4 installation. How that reconstruction is built is kept there, with
            // the objects it names.
            [(GrimoireSchemaTransactionTier.Core, 5)] =
                "35B3B5AD90B8BE3571516C88CB0FDF4F8E61712F86F8D1134D07D92B3F980AC1",

            // Read out of the Core head tree before any object file was edited for
            // version 6 and before the tier's published computation moved to the normalized one. It is
            // therefore a raw value, like every pin above it and unlike the head fingerprint Core
            // publishes from version 6 onward, and that is not an inconsistency: this is the number a
            // version-5 installation wrote into grimoire_feature_schemas, so it is the only number that
            // can recognize one. CoreSchemaVersionFiveFixture reconstructs that tree and a test hashes
            // it raw, so a wrong value here fails there rather than against every operator's version-5
            // installation.
            [(GrimoireSchemaTransactionTier.Core, 6)] =
                "EFD0E3F2981B3462337E83BAAD2BE696AD3279452E85A11903CA6B636AC1B6F9",

            // Read out of the normalized Core version-6 head tree immediately before
            // saga_extraction_watermarks.sql gained its sequence cursor and
            // assistant_entry_finalizations.sql gained its replay frontier. Core has published
            // normalized fingerprints since version 6, so this pin deliberately uses the normalized
            // computation rather than the raw computation used by the older pins.
            // CoreSchemaVersionSixFixture reconstructs that tree and proves the literal below still
            // identifies it.
            [(GrimoireSchemaTransactionTier.Core, 7)] =
                "410CB4FD182E22CB7FA72955E337296177A2A0E92ACB4AF73137236285B0D8CB",

            // Read out of the normalized Core version-7 head tree immediately before Sessions.sql
            // changed TotalCostUsd from NUMERIC affinity to EF's exact decimal TEXT mapping.
            // CoreSchemaVersionSevenFixture reconstructs that tree and proves this literal still
            // recognizes an installation that published it.
            [(GrimoireSchemaTransactionTier.Core, 8)] =
                "814D62096F2A034B8CD8092FBA4D5A6A83BE22E2976EE4EECFEB6D3C9FB1E24A",

            // Captured from the normalized Core version-8 head before any authoritative USD column
            // or UTC-instant diagnostic object was edited for version 9. Core has published the
            // normalized computation since version 6. Version 8 shipped only inside this version-9
            // change, but its intermediate journal identity still has to name the exact tree produced
            // by the version-8 step before the version-9 step can accept it.
            [(GrimoireSchemaTransactionTier.Core, 9)] =
                "D1BC1D6158669F4E1070B7D7B00CA2F5697E3E6CCC9081EEA15167CE8D49C7B6",

            // Captured from the normalized Core version-9 head immediately before the private
            // batch-accounting recovery claim table was added. CoreSchemaVersionNineFixture removes
            // only that new object from the shipped tree and proves this pin still names version 9.
            [(GrimoireSchemaTransactionTier.Core, 10)] =
                "B0C9CE2CA6C343080B23E8DA8D79E6E3BC14B1120862C71C0095CC6B4668AD5E",

            // Captured before any version-11 head edit. The version-10 fixture freezes every
            // replaced object and excludes historical Lexicon provenance to preserve this identity.
            [(GrimoireSchemaTransactionTier.Core, 11)] =
                "B484778B9288D99C4337FA3C95BEB56B95FDAE6B1D149C6A9A2A822591BBE951",

            [(GrimoireSchemaTransactionTier.Core, 12)] =
                "A42B44B75CC2EA1E3D8E1949A37EE82D6D4D4DB37AA3335F732A54788DC9FF0B",

            // Captured from the normalized Core version-12 head before any version-13 head edit.
            // CoreSchemaVersionTwelveFixture removes the memory_erasure_ objects, freezes the three
            // disclosure tables whose text version 13 changes, and proves this literal still names
            // version 12. Its frozen copies also keep the raw version-1 to version-5 pins still.
            [(GrimoireSchemaTransactionTier.Core, 13)] =
                "616E371CA834F78D84C484E4918C4124F8399686B17E1E8D497557303C08063B",

            // Captured from the normalized Core version-13 head before any version-14 head edit.
            // CoreSchemaVersionThirteenFixture freezes the three tables version 14 appends an index to
            // and proves this literal still names version 13.
            [(GrimoireSchemaTransactionTier.Core, 14)] =
                "E46E5902803F25CD43236A77882E5B057374A7B902840E0AC1308427513A8D84",

            // Captured from the normalized Core version-14 head before any version-15 head edit.
            // CoreSchemaVersionFourteenFixture freezes the table version 15 appends indexes to and proves
            // this literal still names version 14.
            [(GrimoireSchemaTransactionTier.Core, 15)] =
                "F699757C9C5F2EDA486ECBF0CD1017762936D5730B8C01557FB33E5338347372",

            // Read out of the Covenant canonical head tree immediately before the curation objects were
            // added. Nothing can recompute it either. CovenantCanonicalSchemaVersionOneFixture
            // reconstructs that tree by removing those objects from the shipped list and a test hashes
            // it, so a wrong value here fails there rather than against every operator's version-1
            // installation.
            [(GrimoireSchemaTransactionTier.Core, 16)] =
                "24765BDDB071B091B7DE145F23A87FBEF5E1D3487D71B835C139B9C4067AC4E6",

            // Captured from the normalized Core version-16 head before any Long Rest object edit.
            [(GrimoireSchemaTransactionTier.Core, 17)] =
                "C29DE2AB1E2D134F8F2C1D989F908127CBAE8B1EF417BAE149ABE8FC1BEC4E5C",

            [(GrimoireSchemaTransactionTier.Core, 18)] =
                "91088B7AAFED7C79D0D737836E96071D4F7586535BE49596226F33E9ACA08ACA",

            // Captured from the published v18 catalog before any v19 head edits.
            [(GrimoireSchemaTransactionTier.Core, 19)] =
                "077C7BC1524C581489538ACEDCF7F3BED9C0C076F88B03A2718CF2BAF8EF1FD7",

            // Captured from the published v19 catalog before adding exact committed Saga use.
            [(GrimoireSchemaTransactionTier.Core, 20)] =
                "5FB2D2B1187D76CE5900B9A984C00312452E6F0BD45EFC2E69D8BDF20EA2B204",

            // Captured from the published v20 catalog before adding immutable retention snapshots.
            [(GrimoireSchemaTransactionTier.Core, 21)] =
                "9416EC4081548FEECE664D293FFC8ED5CB97C6E62FF0003CF286DB04FCEAFA38",

            // Captured from the published v21 catalog before indexing outstanding reservations.
            [(GrimoireSchemaTransactionTier.Core, 22)] =
                "868DC0B0ADF204E1037B2970EAF8BAB780029297C7E17F1336214D7DCABD4E42",

            // Captured from the published v22 catalog before indexing retention identity and accounting.
            [(GrimoireSchemaTransactionTier.Core, 23)] =
                "7777286981B12C5727713341CF25E4112124FD0CBC52B611A648FB31281AEA43",

            // Captured from the published v23 catalog before indexing Campaign continuity closure.
            [(GrimoireSchemaTransactionTier.Core, 24)] =
                "2861C4C010C5398840BC2B626ED7FEED910E2882B0ABAD5CBC9DD7F15C669303",

            // Captured from the unchanged published Core24 catalog before shared Campaign provenance.
            [(GrimoireSchemaTransactionTier.Core, 25)] =
                "2D7C2C480B7345D3CDBE7A6EAF05BB131E70D2ADB7E1BD940B45A32959609028",

            // Captured before the Core26 DAG schema edits.
            [(GrimoireSchemaTransactionTier.Core, 26)] =
                "4CD45949338193A2EDB9B54D990D0579763FB4BB0E12FB68C2447BEFE0177B20",

            [(GrimoireSchemaTransactionTier.Core, 27)] = "9B9BE8D38636742B481D8C4A35BC1C84262AC4DA99373652B22FBB44517462A9",

            [(GrimoireSchemaTransactionTier.Core, 28)] = "0834A2F4845EDF04B1F27B13C9F63F88CCF38F2A15BE1EC7AA3048745EA3DFDB",

            // Captured from the complete unchanged Core28 catalog before the model analytics index.
            [(GrimoireSchemaTransactionTier.Core, 29)] = "B7272C386885847EFD43C155BD19A7B89F18ECD4699954F5F3872367E97CF7E8",

            // Frozen complete Core29 catalog before subject ownership and provenance access paths.
            [(GrimoireSchemaTransactionTier.Core, 30)] = "6DBB71B928E774E8865537BD28CF559EC195981021746160252217408A04A59C",

            // Frozen complete Core30 catalog before workspace scope access paths.
            [(GrimoireSchemaTransactionTier.Core, 31)] = "1D6CCB39EABA6E314F963E8B330E8FDDE44DD4B027EA94A63C68C959D19950CA",

            // Frozen complete Core31 catalog before indexed projection conflict deletes.
            [(GrimoireSchemaTransactionTier.Core, 32)] = "11091ED68F18B87241A0C4AA1FBB841A447CA99C1BCC6A6B230FBFBD6F3964F2",

            [(GrimoireSchemaTransactionTier.CovenantCanonical, 2)] =
                "7F906C4C832FDF824EC3B6A56431E9E6098DC9BB83EDA5BAE02EC62CE3B4E105",

            // Core33 changes only data; the complete Core32 physical catalog is frozen unchanged.
            [(GrimoireSchemaTransactionTier.Core, 33)] = "1C23045251AE40A0439B47177D82B88629FB24D0FE3A95FEEFDE43441F2EB64A",

            // Core33's data-only correction retained the frozen Core32 physical catalog.
            [(GrimoireSchemaTransactionTier.Core, 34)] = "1C23045251AE40A0439B47177D82B88629FB24D0FE3A95FEEFDE43441F2EB64A",

            // Frozen complete Core34 catalog; retiring optional mirrors changes no canonical object.
            [(GrimoireSchemaTransactionTier.Core, 35)] = "1243F9B7B5256B4C07A71E030C145D20804297950101E93A5E411510D872E148",

            // Frozen Core35 catalog before the standalone attachment retrieval index.
            [(GrimoireSchemaTransactionTier.Core, 36)] = "1243F9B7B5256B4C07A71E030C145D20804297950101E93A5E411510D872E148",

            // Published Core39 before the normalized reservation identity index.
            [(GrimoireSchemaTransactionTier.Core, 40)] = "8039D59876DB73F0B03CEFBB9A24364376B057F603099F57AE4FFA1407FBD448",

            // Published Core40 before Session tool invocation evidence.
            [(GrimoireSchemaTransactionTier.Core, 41)] = "FEEE1C2184FD0748760F91F4121FD675E2C977FFC406B609A6FD0E58FFE97E59",

            [(GrimoireSchemaTransactionTier.Core, 42)] = "07294998C49940585EF4E77A45D77DA18841CDE4B94B32BFF246DA1802D5267B",

            [(GrimoireSchemaTransactionTier.Core, 43)] = Core42SourceFingerprint,

            [(GrimoireSchemaTransactionTier.Core, 44)] = Core43SourceFingerprint,

            [(GrimoireSchemaTransactionTier.Core, 45)] = Core44SourceFingerprint,

            [(GrimoireSchemaTransactionTier.Core, 39)] = "614F0BD1685656251669D0268734BB045B805B85AD4CD43D9DEDAEA83E4A71B5",

            [(GrimoireSchemaTransactionTier.Core, 38)] = "72BC0F63C58D1B0E0A2E2A6A2FA2C2491506F5983289019CDD5D24AED7A1D634",

            // Frozen Core36 catalog before the quantized embedding companions.
            [(GrimoireSchemaTransactionTier.Core, 37)] = "8CFAF4E4E58C6664E1509F0414CD4406984F2D6AA0BC61E36CF1ECF1DB567EF6",

            // Read out of the Covenant canonical head tree immediately before covenant_versions.sql
            // admitted receipt-free AgentApproved retirements. CovenantCanonicalSchemaVersionTwoFixture
            // reconstructs that tree with its frozen table resource and hashes it, so a wrong value here
            // fails before any version-two installation can be refused during the rebuild.
            [(GrimoireSchemaTransactionTier.CovenantCanonical, 3)] =
                "BC0914DABEF7A54B0637E66697EE47CC7F2077E67B40BCE6D824EDE2913EDC61",

            // Captured from the exact raw Covenant canonical version-3 head published by commit
            // 1e89b6e5, immediately before its UTC-instant diagnostic object was added for version 4.
            // This tier still publishes the raw computation, so the pin deliberately does too.
            [(GrimoireSchemaTransactionTier.CovenantCanonical, 4)] =
                "E85966D8DA8878566A10B08A75FBDD623064D0D7FABCFEBF4CA17F24A9E66BB1",

            [(GrimoireSchemaTransactionTier.CovenantCanonical, 5)] =
                "7E7B7B2B590EA4A4D4EEA8A0C463E813319BECA7E07750CAF51258F5BA35C6A2",

            // Captured from the raw Covenant canonical version-5 head before any version-6 head edit.
            // This tier still publishes the raw computation, so the pin does too.
            // CovenantCanonicalSchemaVersionFiveFixture removes the three objects version 6 added,
            // freezes the thirteen objects whose text version 6 changes, and proves this literal still
            // names version 5. Its frozen copies also keep the older canonical pins still.
            [(GrimoireSchemaTransactionTier.CovenantCanonical, 6)] =
                "E4C4284B895BBBE50515D18FAC6066348D73C3A7D166F434B96BA675697DA925",

            // Captured from the exact unchanged version-6 head before erasure ownership indexes.
            [(GrimoireSchemaTransactionTier.CovenantCanonical, 7)] =
                "A57D21459F05BED41C7929D3AA2DED80EB32679AB817F2BC81ABC5D8798EC4A5",
        };

    /// <summary>The sweep each step depends on, keyed the same way.</summary>
    private static readonly IReadOnlyDictionary<(GrimoireSchemaTransactionTier Tier, int ToVersion), IGrimoireSchemaBackfill> Backfills =
        new Dictionary<(GrimoireSchemaTransactionTier, int), IGrimoireSchemaBackfill>
        {
            // The Lexicon half of version 2 needs no sweep - its column is NOT NULL DEFAULT '' and every
            // existing row is global the moment it exists - so the step depends on the Saga
            // classification alone.
            [(GrimoireSchemaTransactionTier.Core, 2)] = new SagaMemoryCampaignScopeBackfill(),

            // Version 3's objects are all new, so the step's DDL needs no sweep to be correct. The sweep
            // is what makes it useful: without it the Annals would hold nothing but claims written after
            // the upgrade, and every memory an installation already had would be unexplained.
            [(GrimoireSchemaTransactionTier.Core, 3)] = new MemoryAnnalsBackfill(),

            // Version 5's DDL is the guard triggers, plus the replacement the sweep beneath it cannot
            // run without: session_campaign_bindings_guard_update gains a spelling-only exemption, since
            // the version-four guard aborts every update to a binding whose kind is not 3 and every
            // binding carrying a Campaign has kind 2. The sweep is the half of the step that answers for
            // the data: it counts the identity columns it declares before it touches one, so an
            // installation that already holds the canonical form says so in its log rather than passing
            // silently. It repairs a reference only where the identity it names already exists, and the
            // Campaign columns on their own shape, because those name no stored column at all. The
            // attachment family is where it rewrites data rather than verifying it, and the family moves
            // inside one transaction because members of it join to the parent with no foreign key and
            // nothing but the sweep's own declaration pairs them.
            [(GrimoireSchemaTransactionTier.Core, 5)] = new IdentitySpellingBackfill(),

            // The added sequence column begins null only while this sweep is pending. Each bounded
            // Entry page journals the Session and last proven sequence in the same transaction; only a
            // page that reaches the first later timestamp or the end replaces the transition-only value
            // with that conservative prefix (or zero where the first Entry is later or none exists).
            // The version is not published until no null remains, and the new write guards prevent a
            // later row from re-entering that state.
            [(GrimoireSchemaTransactionTier.Core, 7)] = new SagaExtractionCursorBackfill(),

            [(GrimoireSchemaTransactionTier.Core, 9)] = new UtcInstantCanonicalizationBackfill(
                "core-utc-instant-canonicalization",
                UtcInstantColumnInventory.CoreVersionNine),

            [(GrimoireSchemaTransactionTier.CovenantCanonical, 4)] = new UtcInstantCanonicalizationBackfill(
                "covenant-utc-instant-canonicalization",
                UtcInstantColumnInventory.CovenantCanonical),

            [(GrimoireSchemaTransactionTier.Core, 12)] = new AnnalReviewEventBackfill(),

            [(GrimoireSchemaTransactionTier.Core, 16)] = new CampaignForkFrontierBackfill(),

            [(GrimoireSchemaTransactionTier.Core, 18)] = new LongRestSourceIdentityBackfill(),

            [(GrimoireSchemaTransactionTier.Core, 28)] = new MemorySearchProjectionBackfill(),

            [(GrimoireSchemaTransactionTier.Core, 33)] = new InstallationTurnQuotaBackfill(),

            [(GrimoireSchemaTransactionTier.Core, 35)] = new LegacyVectorMirrorRetirementBackfill(),

            [(GrimoireSchemaTransactionTier.CovenantCanonical, 5)] = new CovenantReviewEventBackfill(),
        };

    private static readonly Lazy<GrimoireSchemaVersionChainSet> LoadedDefault =
        new(Build, LazyThreadSafetyMode.ExecutionAndPublication);

    internal static GrimoireSchemaVersionChainSet Default => LoadedDefault.Value;

    private static GrimoireSchemaVersionChainSet Build() =>
        new(
        [
            BuildChain(GrimoireSchemaManifests.Core, GrimoireSchemaCatalog.CoreObjects),
            BuildChain(GrimoireSchemaManifests.CovenantCanonical, GrimoireSchemaCatalog.CovenantCanonicalObjects),
            BuildChain(GrimoireSchemaManifests.CovenantAccelerator, GrimoireSchemaCatalog.CovenantAcceleratorObjects),
            BuildChain(GrimoireSchemaManifests.GuildCanonical, GrimoireSchemaCatalog.GuildCanonicalObjects),
        ]);

    private static GrimoireSchemaVersionChain BuildChain(
        GrimoireSchemaManifest headManifest,
        IReadOnlyList<GrimoireSchemaObject> headObjects)
    {
        List<GrimoireSchemaVersionStep> steps = [];

        for (int toVersion = 2; toVersion <= headManifest.Version; toVersion++)
        {
            List<GrimoireSchemaTransitionStatement> statements =
            [
                .. GrimoireSchemaCatalog.TransitionStatements
                    .Where(statement =>
                        statement.TransactionTier == headManifest.TransactionTier
                        && statement.ToVersion == toVersion)
                    .Select(static statement => new GrimoireSchemaTransitionStatement(
                        statement.ResourcePath,
                        statement.Ordinal,
                        statement.Name,
                        statement.Sql,
                        statement.ResourcePath == "Transitions.V26.065_remove_corrupt_legacy_vector_mirrors"
                            ? "tapestry_node_embeddings_vec"
                            : null)),
            ];

            if (!SourcePins.TryGetValue((headManifest.TransactionTier, toVersion), out string? pin))
            {
                throw new InvalidOperationException(
                    $"The {headManifest.TransactionTier} schema step to version {toVersion} has no pinned "
                    + "source-definition fingerprint for the version it leaves. Record the tier's published "
                    + "fingerprint before editing any object file; it cannot be recovered afterwards.");
            }

            _ = Backfills.TryGetValue((headManifest.TransactionTier, toVersion), out IGrimoireSchemaBackfill? backfill);

            steps.Add(
                new GrimoireSchemaVersionStep(
                    headManifest.Family,
                    headManifest.TransactionTier,
                    toVersion - 1,
                    toVersion,
                    pin,
                    statements,
                    backfill));
        }

        return new GrimoireSchemaVersionChain(headManifest, headObjects, steps);
    }
}
