namespace SwarmCore.Coding.RepositorySearch;

public enum RepositorySymbolAction { Definitions, References }
public enum RepositorySymbolRole { Declaration, Definition, Reference }

public sealed record RepositoryCSharpProjects(IReadOnlyList<string> Paths, bool More);

/// <summary>Bound to the physical checkout, its Git revision and the full observed source set.</summary>
public sealed record RepositorySymbolRevision(RepositoryIndexSource Source, string ProjectPath, string Fingerprint);

/// <summary>A checked physical location with one-based UTF-16 line and column coordinates.</summary>
public sealed record RepositorySymbolLocation(string Path, string Sha256, int Line, int Column, int EndLine, int EndColumn);

public sealed record RepositorySymbolHit(string Name, string Signature, string Kind, RepositorySymbolRole Role,
    RepositorySymbolLocation Location, bool CanFindReferences);

public sealed record RepositorySymbolResult(RepositorySymbolRevision Revision, DateTimeOffset CheckedAt,
    int SourceFiles, bool HasCompilerErrors, IReadOnlyList<RepositorySymbolHit> Hits, bool More);
