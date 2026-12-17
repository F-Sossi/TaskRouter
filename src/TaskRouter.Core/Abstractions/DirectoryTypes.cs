namespace TaskRouter.Core.Abstractions;

/// <summary>A person the host can assign work to. The id is the engine's, the name is
/// the host's.</summary>
public sealed record ActorOption(string ActorId, string DisplayName);

/// <summary>An org unit a fork can branch across. The key is the engine's, the name is
/// the host's.</summary>
public sealed record BranchOption(string Key, string DisplayName);

/// <summary>
/// What one of the host's subjects is called and where it lives.
///
/// <para>Every field is nullable because a host may not be able to resolve a subject at all —
/// a deleted document, a subject type this host does not own — and the honest answer is "I do
/// not know" rather than a fabricated label. A caller that gets nulls falls back to the raw
/// subject key and renders the row unclickable, which keeps an orphaned task visible.</para>
///
/// <para><see cref="Url"/> is relative to the app's base — see <c>InboxItem.SubjectUrl</c>
/// for why, and for what happens to one with a leading slash.</para>
/// </summary>
/// <param name="ScopeKey">
/// The <see cref="ScopeOption.Key"/> of the scope the subject is in, compared ordinally, or
/// null if it is in none or the host cannot say. Appended with a default because hosts construct this positionally. A null keeps
/// the subject out of the workload view, which fails closed: nothing says the viewer may see
/// it.
/// </param>
public sealed record SubjectDescriptor(string? Label, string? Subtitle, string? Url, string? ScopeKey = null);

/// <summary>
/// A grouping of subjects the host scopes visibility by: a permission group, a department, a
/// programme. The key is opaque to the engine, and the name is the host's.
///
/// <para>Not an org unit. An org unit is where a <i>task</i> is routed; a scope is what a
/// <i>subject</i> belongs to. The two are independent, and the workload view shows both.</para>
/// </summary>
public sealed record ScopeOption(string Key, string DisplayName);
