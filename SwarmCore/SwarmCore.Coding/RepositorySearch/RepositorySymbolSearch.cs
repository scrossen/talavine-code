using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace SwarmCore.Coding.RepositorySearch;

/// <summary>Bounded local C# navigation over checked, saved source. Compiler metadata never comes from the repository.</summary>
public sealed class RepositorySymbolSearch(string? localCacheRoot = null)
{
    private static readonly SemaphoreSlim AnalysisSlots = new(2);

    public Task<RepositoryCSharpProjects> ListProjectsAsync(CodingWorkspace workspace, Func<CancellationToken, Task>? validateTask = null,
        CancellationToken ct = default)
        => WithinBudgetAsync(token => RepositoryCSharpFrame.ReadProjectsAsync(workspace, localCacheRoot, validateTask, token), ct);

    public Task<RepositorySymbolResult> SearchAsync(CodingWorkspace workspace, string projectPath, string query,
        Func<CancellationToken, Task>? validateTask = null, CancellationToken ct = default)
    {
        query = query.Trim();
        if (query.Length > RepositoryFileIndex.MaxQueryLength) throw new ArgumentException("The C# symbol name is too long.");
        return AnalyzeAsync(workspace, projectPath, null, (compiler, files, token) => Search(compiler, files, query, token), validateTask, ct);
    }

    public Task<RepositorySymbolResult> NavigateAsync(CodingWorkspace workspace, RepositorySymbolRevision expected,
        RepositorySymbolLocation origin, RepositorySymbolAction action, Func<CancellationToken, Task>? validateTask = null, CancellationToken ct = default)
        => AnalyzeAsync(workspace, expected.ProjectPath, expected,
            (compiler, files, token) => Navigate(compiler, files, origin, action, token), validateTask, ct);

    public Task<string> ValidateOpenAsync(CodingWorkspace workspace, RepositorySymbolRevision expected,
        RepositorySymbolLocation location, Func<CancellationToken, Task>? validateTask = null, CancellationToken ct = default)
        => WithinBudgetAsync(async token =>
        {
            var frame = await VerifyAsync(workspace, expected, validateTask, token).ConfigureAwait(false);
            if (!frame.Sources.Any(input => input.File is { } file && file.RelativePath == location.Path && file.Sha256 == location.Sha256)
                || location.Line < 1 || location.Column < 1) throw RepositoryCSharpFrame.Changed();
            return Path.GetFullPath(location.Path, frame.Revision.Source.WorkingRoot);
        }, ct);

    private Task<RepositorySymbolResult> AnalyzeAsync(CodingWorkspace workspace, string projectPath, RepositorySymbolRevision? expected,
        Func<CSharpCompilation, IReadOnlyDictionary<string, RepositoryIndexedFile>, CancellationToken, IEnumerable<RepositorySymbolHit>> lookup,
        Func<CancellationToken, Task>? validateTask, CancellationToken ct)
        => WithinBudgetAsync(async token =>
        {
            await AnalysisSlots.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var frame = await RepositoryCSharpFrame.CaptureAsync(workspace, projectPath, localCacheRoot, validateTask, includeText: true, token)
                    .ConfigureAwait(false);
                if (expected is not null && frame.Revision != expected) throw RepositoryCSharpFrame.Changed();
                var compiler = RepositoryCSharpCompilation.Create(frame, token);
                var files = frame.Sources.ToDictionary(source => source.File!.RelativePath, source => source.File!, StringComparer.Ordinal);
                var errors = compiler.GetDiagnostics(token).Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
                if (errors && expected is not null)
                    throw new InvalidOperationException("Fix the saved project's compiler errors before following definitions or references.");
                var hits = lookup(compiler, files, token).Distinct().Take(RepositoryFileIndex.MaxResults + 1).ToArray();
                await VerifyAsync(workspace, frame.Revision, validateTask, token).ConfigureAwait(false);
                return new RepositorySymbolResult(frame.Revision, DateTimeOffset.UtcNow, files.Count, errors,
                    hits.Take(RepositoryFileIndex.MaxResults).ToArray(), hits.Length > RepositoryFileIndex.MaxResults);
            }
            finally { AnalysisSlots.Release(); }
        }, ct);

    private async Task<RepositoryCSharpFrame> VerifyAsync(CodingWorkspace workspace, RepositorySymbolRevision expected,
        Func<CancellationToken, Task>? validateTask, CancellationToken ct)
    {
        var current = await RepositoryCSharpFrame.CaptureAsync(workspace, expected.ProjectPath, localCacheRoot, validateTask, includeText: false, ct)
            .ConfigureAwait(false);
        if (current.Revision != expected) throw RepositoryCSharpFrame.Changed();
        return current;
    }

    private static IEnumerable<RepositorySymbolHit> Search(CSharpCompilation compiler, IReadOnlyDictionary<string, RepositoryIndexedFile> files,
        string query, CancellationToken ct)
    {
        foreach (var tree in compiler.SyntaxTrees.Where(tree => files.ContainsKey(tree.FilePath)))
        {
            var model = compiler.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot(ct).DescendantNodes())
            {
                ct.ThrowIfCancellationRequested();
                if (!IsDeclaration(node) || model.GetDeclaredSymbol(node, ct) is not { Name.Length: > 0 } symbol
                    || !DisplayName(symbol).Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var location in symbol.Locations.Where(location => location.SourceTree == tree))
                    yield return Hit(symbol, tree, location.SourceSpan, files[tree.FilePath], RepositorySymbolRole.Declaration);
            }
        }
    }

    private static IEnumerable<RepositorySymbolHit> Navigate(CSharpCompilation compiler, IReadOnlyDictionary<string, RepositoryIndexedFile> files,
        RepositorySymbolLocation origin, RepositorySymbolAction action, CancellationToken ct)
    {
        if (!files.TryGetValue(origin.Path, out var file) || file.Sha256 != origin.Sha256) throw RepositoryCSharpFrame.Changed();
        var tree = compiler.SyntaxTrees.First(item => item.FilePath == origin.Path);
        var lines = tree.GetText(ct).Lines;
        if (origin.Line < 1 || origin.Line > lines.Count || origin.Column < 1
            || origin.Column > lines[origin.Line - 1].Span.Length) throw RepositoryCSharpFrame.Changed();
        var position = lines[origin.Line - 1].Start + origin.Column - 1;
        var token = tree.GetRoot(ct).FindToken(position);
        var model = compiler.GetSemanticModel(tree);
        var symbol = AtPosition(model, token, position, ct);
        if (symbol is null) throw new InvalidOperationException("The compiler could not resolve a symbol at this saved source location.");
        var canonical = Canonical(symbol);
        if (action == RepositorySymbolAction.Definitions)
        {
            foreach (var location in canonical.Locations)
                if (location.SourceTree is { } target && files.TryGetValue(target.FilePath, out var targetFile))
                    yield return Hit(canonical, target, location.SourceSpan, targetFile, RepositorySymbolRole.Definition);
            yield break;
        }
        if (action != RepositorySymbolAction.References) throw new ArgumentOutOfRangeException(nameof(action));
        if (!SupportsReferences(canonical))
            throw new InvalidOperationException("Reference search is unavailable for this C# declaration.");
        foreach (var referenceTree in compiler.SyntaxTrees.Where(item => files.ContainsKey(item.FilePath)))
        {
            var references = compiler.GetSemanticModel(referenceTree);
            foreach (var node in referenceTree.GetRoot(ct).DescendantNodes())
            {
                ct.ThrowIfCancellationRequested();
                if (ResolveReference(references, node, ct) is { } reference
                    && SymbolEqualityComparer.Default.Equals(Canonical(reference.Symbol), canonical))
                    yield return Hit(canonical, referenceTree, reference.Span, files[referenceTree.FilePath], RepositorySymbolRole.Reference);
            }
        }
    }

    private static ISymbol? AtPosition(SemanticModel model, SyntaxToken token, int position, CancellationToken ct)
    {
        if (!token.Span.Contains(position) || token.Parent is not { } parent) return null;
        foreach (var node in parent.AncestorsAndSelf())
        {
            if (ResolveReference(model, node, ct) is { } reference && reference.Span.Contains(position)) return reference.Symbol;
            if (IsDeclaration(node) && model.GetDeclaredSymbol(node, ct) is { } symbol
                && symbol.Locations.Any(location => location.SourceTree == node.SyntaxTree && location.SourceSpan.Contains(position)))
                return symbol;
        }
        return null;
    }

    private static (ISymbol Symbol, TextSpan Span)? ResolveReference(SemanticModel model, SyntaxNode node, CancellationToken ct)
    {
        var token = node switch
        {
            SimpleNameSyntax name => name.Identifier,
            BaseObjectCreationExpressionSyntax creation => creation.NewKeyword,
            ConstructorInitializerSyntax initializer => initializer.ThisOrBaseKeyword,
            ElementAccessExpressionSyntax access => access.ArgumentList.OpenBracketToken,
            ElementBindingExpressionSyntax access => access.ArgumentList.OpenBracketToken,
            ImplicitElementAccessSyntax access => access.ArgumentList.OpenBracketToken,
            BinaryExpressionSyntax operation => operation.OperatorToken,
            PrefixUnaryExpressionSyntax operation => operation.OperatorToken,
            PostfixUnaryExpressionSyntax operation => operation.OperatorToken,
            AssignmentExpressionSyntax operation => operation.OperatorToken,
            _ => default
        };
        if (token.RawKind == 0 || token.IsMissing) return null;
        ISymbol? symbol = node switch
        {
            IdentifierNameSyntax identifier when model.GetAliasInfo(identifier, ct) is { } alias => alias.Target,
            SimpleNameSyntax or ConstructorInitializerSyntax => model.GetSymbolInfo(node, ct).Symbol,
            _ => model.GetOperation(node, ct) switch
            {
                IObjectCreationOperation creation => creation.Constructor,
                IPropertyReferenceOperation { Property.IsIndexer: true } indexer => indexer.Property,
                IBinaryOperation operation => operation.OperatorMethod,
                IUnaryOperation operation => operation.OperatorMethod,
                IIncrementOrDecrementOperation operation => operation.OperatorMethod,
                ICompoundAssignmentOperation operation => operation.OperatorMethod,
                _ => null
            }
        };
        return symbol is null ? null : (symbol, token.Span);
    }

    private static string DisplayName(ISymbol symbol) => symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor
        ? constructor.ContainingType.Name : symbol.Name;

    private static bool SupportsReferences(ISymbol symbol)
        => symbol is not IMethodSymbol { MethodKind: MethodKind.Conversion or MethodKind.StaticConstructor or MethodKind.Destructor }
            && symbol.Name is not ("op_True" or "op_False");

    private static ISymbol Canonical(ISymbol symbol)
        => (symbol is IMethodSymbol { ReducedFrom: { } extension } ? extension : symbol).OriginalDefinition;

    private static bool IsDeclaration(SyntaxNode node) => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax
        or BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax
        or EnumMemberDeclarationSyntax or LocalFunctionStatementSyntax or TypeParameterSyntax;

    private static RepositorySymbolHit Hit(ISymbol symbol, SyntaxTree tree, TextSpan span, RepositoryIndexedFile file, RepositorySymbolRole role)
    {
        var location = tree.GetLineSpan(span);
        return new(DisplayName(symbol), symbol.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), symbol.Kind.ToString(), role,
            new(file.RelativePath, file.Sha256, location.StartLinePosition.Line + 1, location.StartLinePosition.Character + 1,
                location.EndLinePosition.Line + 1, location.EndLinePosition.Character + 1), SupportsReferences(symbol));
    }

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try { return await operation(budget.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Local C# analysis took too long. Choose a smaller project."); }
    }
}
