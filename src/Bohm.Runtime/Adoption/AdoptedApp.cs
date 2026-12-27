namespace Bohm.Runtime.Adoption;

/// <summary>
/// An HTML application taken in as-is. Its identity is issued at adoption and never derived from
/// the file: editing the file or moving it does not turn it into a different application, and a
/// revised file the person takes in as a new revision stays the same application with the same data.
/// </summary>
/// <param name="Id">Issued identifier: 32 lowercase hexadecimal characters, usable as a DNS label.</param>
/// <param name="AdoptedAt">When the application was first adopted. A new revision does not change it.</param>
/// <param name="Source">Where the bytes of the current revision came from.</param>
/// <param name="Protection">
/// How the application's stored data is protected at rest. Only <c>"none"</c> exists today; the
/// field is present so that adding protection does not change the record's shape.
/// </param>
/// <param name="Revision">The revision in use: 1 for the adopted file, higher for each revision taken in since.</param>
/// <param name="RevisedAt">When the revision in use was taken in; <see langword="null"/> for the first.</param>
/// <param name="ArchivedAt">
/// When the person put the application away; <see langword="null"/> while it is in use. Archiving
/// changes nothing but this mark: the code, the data, the revisions and the usage record stay where
/// they are, so restoring it brings back exactly what was there.
/// </param>
/// <param name="Unsaved">
/// A result made for the person (a generated page) that they have not kept yet. It stays out of the
/// person's applications until kept; once left, it goes after <see cref="AdoptionCatalog.UnsavedRetention"/>.
/// An application the person adopted themselves is never unsaved.
/// </param>
/// <param name="LeftAt">
/// When the person last left an unsaved application (closed its tab); <see langword="null"/> while it
/// is open or for a saved one. Its retention counts from here.
/// </param>
/// <param name="Title">
/// The application's name when it is not read from its file: the name the runtime gave an application it
/// made (a result's title), or — from its first new revision on — the name the application had from the
/// file it was adopted from, so that a revision (an applied change, or a file downloaded again under a
/// numbered name) does not rename it. <see langword="null"/> for an adopted file never revised, which is
/// known by that file. Once set, it stays until the person renames the application.
/// </param>
/// <param name="ForkedFrom">
/// The application this one was taken in separately from — a package of an application already here,
/// taken in under a new identity so both stay. <see langword="null"/> for every other application.
/// Informational: nothing follows the original's updates.
/// </param>
/// <param name="InstalledFrom">
/// The registry the application was last installed or updated from on this computer, so a newer version
/// there can arrive as a proposal. <see langword="null"/> for an application from anywhere else. It is this
/// computer's record: a package made of the application does not carry it.
/// </param>
/// <param name="ReceivedAt">
/// When the application was taken in from a package as the same application, so that days counted here start
/// here and not where it was first adopted. <see langword="null"/> for an application adopted on this computer,
/// one taken in separately (<paramref name="AdoptedAt"/> says it), a folder taken back in, and records written before
/// this was noted. It is this computer's record: a package made of the application does not carry it.
/// </param>
public sealed record AdoptedApp(string Id, DateTimeOffset AdoptedAt, AdoptionSource Source, string Protection, int Revision = 1, DateTimeOffset? RevisedAt = null,
    DateTimeOffset? ArchivedAt = null, bool Unsaved = false, DateTimeOffset? LeftAt = null, string? Title = null, AppFork? ForkedFrom = null,
    AppInstall? InstalledFrom = null, DateTimeOffset? ReceivedAt = null);

/// <summary>Where an application was installed from: a registry, the channel followed and the version taken.</summary>
/// <param name="Registry">The registry's root, as given when installing.</param>
/// <param name="Channel">The channel followed (<see cref="AppRegistry.DefaultChannel"/> unless the version taken was only on another).</param>
/// <param name="Version">The published version taken.</param>
public sealed record AppInstall(string Registry, string Channel, string Version);

/// <summary>Where an application taken in separately came from: the package's application and the version it was published as.</summary>
/// <param name="Id">The identifier of the application in the package.</param>
/// <param name="Name">The name the package gave it.</param>
/// <param name="Version">The published version of the package.</param>
public sealed record AppFork(string Id, string Name, string Version);

/// <summary>The file a revision of an application was taken in from.</summary>
/// <param name="Sha256">Lowercase hexadecimal SHA-256 of the adopted bytes.</param>
/// <param name="OriginalPath">
/// Path the file was adopted from, if known. Informational: it is used to tell the person that a
/// file at the same path was adopted before, never to decide that two applications are the same.
/// </param>
/// <param name="Size">Length of the adopted bytes.</param>
/// <param name="GeneratedBy">
/// The AI model that wrote this code, when Bohm made or changed it with one (<c>provider/model</c> as the caller
/// named it) — so what is passed on can say it was made with AI and with which. <see langword="null"/> for a file
/// a person brought in, which Bohm did not write.
/// </param>
public sealed record AdoptionSource(string Sha256, string? OriginalPath, long Size, string? GeneratedBy = null);

/// <summary>One revision of an application, as its history shows it.</summary>
/// <param name="Revision">The revision's number.</param>
/// <param name="Previous">The revision it was taken in over; <see langword="null"/> for the first.</param>
/// <param name="TakenInAt">When it was taken in (for the first revision, when the application was adopted).</param>
/// <param name="Source">Where its bytes came from — <see cref="AdoptionSource.OriginalPath"/> is <see langword="null"/> for a revision made without a file (an applied change).</param>
/// <param name="InUse">Whether it is the revision the application runs now.</param>
/// <param name="Undone">
/// When the application was put back from this revision to the one before it, the data this revision
/// had written was kept aside (<c>data-undone.json</c> in its folder); this says where that data stands
/// against the data now. <see langword="null"/> when the application was never put back from it.
/// </param>
/// <param name="Request">For a revision made by a change the person asked for, their words; otherwise <see langword="null"/>.</param>
/// <param name="RestoredFrom">For a revision that went back to the code of an earlier one, that revision's number; otherwise <see langword="null"/>.</param>
/// <param name="Incoming">For kept data that is <see cref="UndoneData.Mergeable"/>, how many changes merging would take in (a key, a property or a record each); otherwise <see langword="null"/>.</param>
public sealed record AppRevision(int Revision, int? Previous, DateTimeOffset TakenInAt, AdoptionSource Source, bool InUse, UndoneData? Undone,
    string? Request = null, int? RestoredFrom = null, int? Incoming = null);

/// <summary>Where the data a revision wrote, kept aside when the application was put back from it, stands against the data now.</summary>
public enum UndoneData
{
    /// <summary>
    /// Nothing was written since going back (the data is still what it was restored to), and the code in
    /// use reads every key of the kept data: taking it back in replaces nothing the person made since.
    /// </summary>
    Importable,

    /// <summary>The data now is the kept data — it was taken back in. Undoing that restores the data it replaced.</summary>
    Imported,

    /// <summary>
    /// Something was written since going back that cannot be merged with the kept data — both changed the same value
    /// differently — or the code in use does not read the kept data's keys: taking it back in would lose or misread
    /// data, so it stays a file in the application's folder.
    /// </summary>
    Diverged,

    /// <summary>
    /// Something was written since going back, and the kept data merges with it without a conflict (each side
    /// changed different things — typically both added records): merging takes the kept changes in and loses nothing.
    /// </summary>
    Mergeable,

    /// <summary>The data now is what merging made, unchanged since. Undoing that restores the data merging started from.</summary>
    Merged,

    /// <summary>
    /// Everything the kept data has is in the data now (it was merged or taken in, and written on since): nothing is
    /// left only in the file, and there is nothing to merge.
    /// </summary>
    Included,
}

/// <summary>How an earlier adoption matches a file about to be adopted.</summary>
public enum AdoptionMatchKind
{
    /// <summary>The same bytes were adopted before.</summary>
    SameBytes,

    /// <summary>Different bytes were adopted before from a file at the same original path.</summary>
    SameOriginalPath,

    /// <summary>
    /// Different bytes were adopted before from a file in the same folder whose name is this one's but
    /// for the number a browser adds to a repeated download: <c>loans (1).html</c> next to <c>loans.html</c>.
    /// </summary>
    SameName,

    /// <summary>
    /// Different bytes, from no path this application was taken in from, whose source names every key the
    /// application has stored — a revised copy saved under another name, or moved, that would read its data.
    /// </summary>
    SameStoredKeys,
}

/// <summary>An earlier adoption reported by <see cref="AdoptionCatalog.FindEarlierAdoptionsAsync"/>.</summary>
public sealed record AdoptionMatch(AdoptedApp App, AdoptionMatchKind Kind);

/// <summary>What <see cref="AdoptionCatalog.ReadListingAsync"/> found under the data root.</summary>
/// <param name="Apps">The applications whose record was read, oldest first.</param>
/// <param name="Unreadable">Application folders whose record could not be read, left exactly as they are.</param>
public sealed record CatalogListing(IReadOnlyList<AdoptedApp> Apps, IReadOnlyList<UnreadableApp> Unreadable);

/// <summary>An application folder whose record could not be read. Nothing in it was changed.</summary>
/// <param name="Id">The folder's identifier.</param>
/// <param name="Kind"><see cref="CannotOpen"/> or <see cref="Damaged"/>.</param>
/// <param name="Detail">What the operating system or the reader said, for a person helping out — not for display as is.</param>
public sealed record UnreadableApp(string Id, string Kind, string Detail)
{
    /// <summary>
    /// The operating system could not open the record right now — for example a file kept only in
    /// the cloud while there is no connection, or one another program holds. It may open later.
    /// </summary>
    public const string CannotOpen = "cannotOpen";

    /// <summary>The record is missing or is not in a known format.</summary>
    public const string Damaged = "damaged";

    /// <summary>
    /// A removal for good stopped before the folder reached the recycle bin (the runtime ended in
    /// between). The folder, data included, is still under the data root; it is not in the list.
    /// </summary>
    public const string InterruptedRemoval = "interruptedRemoval";
}

/// <summary>An application removed for good, as far as it is remembered: when it came, how far it was revised, and when it was put away and removed.</summary>
public sealed record RemovedApp(string Id, DateTimeOffset AdoptedAt, int Revision, DateTimeOffset? ArchivedAt, DateTimeOffset RemovedAt);
