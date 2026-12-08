using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Lanyard.Tests.DataAccess;

// Every EF Core query the app runs must carry .TagWith("what this query does"), so the SQL that
// turns up in logs, pg_stat_statements and Railway traces explains itself (.TagWithCallSite() only
// says where it came from). This reads the server source with Roslyn: each call that runs a query
// (ToListAsync, FirstOrDefault, CountAsync, ExecuteUpdateAsync, ...) must have a TagWith somewhere
// in the query it runs - in the same chain, or where the local variable holding the query was
// built, or in the helper method that returned it. DbSet.Find/FindAsync can't be tagged, so they
// fail too: use .TagWith(...).FirstOrDefaultAsync(x => x.Id == id) instead.
[TestClass]
public class QueryTagCoverageTests
{
    private static readonly string[] ProjectDirs =
    [
        "src/Lanyard.Infrastructure",
        "src/Lanyard.Server/LanyardServices",
        "src/Lanyard.Server/LanyardAPI",
        "src/Lanyard.Server/LanyardApp"
    ];

    // Enumerable methods that run a query when called on an IQueryable (the rest resolve to
    // Queryable overloads and are composed into the query).
    private static readonly HashSet<string> EnumerableMaterialisers =
        ["ToList", "ToArray", "ToDictionary", "ToHashSet", "ToLookup", "AsEnumerable"];

    // Names used by the plain-text check of @code blocks in .razor files, which aren't C# files
    // Roslyn can bind.
    private static readonly HashSet<string> RazorTerminals =
    [
        "ToListAsync", "ToArrayAsync", "FirstOrDefaultAsync", "FirstAsync", "SingleOrDefaultAsync",
        "SingleAsync", "AnyAsync", "AllAsync", "CountAsync", "LongCountAsync", "SumAsync", "MaxAsync",
        "MinAsync", "AverageAsync", "ToDictionaryAsync", "ToHashSetAsync", "ToLookupAsync",
        "ExecuteUpdateAsync", "ExecuteDeleteAsync", "LastOrDefaultAsync", "LastAsync", "ContainsAsync",
        "AsAsyncEnumerable", "ForEachAsync", "FindAsync"
    ];

    [TestMethod]
    public void EveryEfQuery_HasATagWith()
    {
        string root = RepoRoot();
        List<MetadataReference> references = References();
        List<string> offenders = [];

        foreach (string projectDir in ProjectDirs)
        {
            List<SyntaxTree> trees = SourceFiles(Path.Combine(root, projectDir), "*.cs")
                .Select(path => CSharpSyntaxTree.ParseText(
                    File.ReadAllText(path),
                    new CSharpParseOptions(LanguageVersion.Preview),
                    path))
                .ToList();

            // The SDK writes the project's implicit usings (ImplicitUsings) to obj/; without them
            // nothing binds. Only scanned for binding, never for queries.
            List<SyntaxTree> globalUsings = GlobalUsings(Path.Combine(root, projectDir));

            CSharpCompilation compilation = CSharpCompilation.Create(
                "QueryTagScan",
                trees.Concat(globalUsings),
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

            foreach (SyntaxTree tree in trees)
            {
                SemanticModel model = compilation.GetSemanticModel(tree);
                foreach (InvocationExpressionSyntax invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    string? problem = Check(invocation, model);
                    if (problem is null)
                    {
                        continue;
                    }

                    int line = invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                    offenders.Add($"{Path.GetRelativePath(root, tree.FilePath)}:{line} {problem}");
                }
            }
        }

        offenders.AddRange(RazorOffenders(root));

        Assert.IsTrue(offenders.Count == 0,
            $"{offenders.Count} EF queries have no .TagWith(\"what this query does\"). Add one to each query "
            + "(next to .TagWithCallSite()):\n" + string.Join('\n', offenders.Order()));
    }

    // The scan must actually be finding queries - a broken reference list would bind nothing and
    // pass vacuously.
    [TestMethod]
    public void Scan_FindsQueries()
    {
        string root = RepoRoot();
        string path = Path.Combine(root, "src/Lanyard.Infrastructure/DataAccess/DatabaseSeeder.cs");
        SyntaxTree tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), new CSharpParseOptions(LanguageVersion.Preview), path);
        CSharpCompilation compilation = CSharpCompilation.Create("QueryTagScan", [tree], References());
        SemanticModel model = compilation.GetSemanticModel(tree);

        int queries = tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Count(i => IsQueryExecution(i, model, out _));

        Assert.IsTrue(queries > 0, "The scan found no EF queries in DatabaseSeeder.cs - its references are probably broken.");
    }

    private static string? Check(InvocationExpressionSyntax invocation, SemanticModel model)
    {
        if (IsEfTagWith(invocation, model))
        {
            // A constant, meaningful line: an interpolated tag makes every call a different SQL
            // text (and can leak ids or names into logs), and an empty one explains nothing.
            return invocation.ArgumentList.Arguments.Count == 1
                   && invocation.ArgumentList.Arguments[0].Expression is LiteralExpressionSyntax { Token.ValueText.Length: > 10 }
                ? null
                : "TagWith needs a plain string literal saying what the query does";
        }

        if (!IsQueryExecution(invocation, model, out IMethodSymbol? method))
        {
            return null;
        }

        if (method!.Name is "Find" or "FindAsync")
        {
            return $"{method.Name} can't be tagged - use .TagWith(...).FirstOrDefaultAsync(x => x.Id == id)";
        }

        // A query inside an expression tree (a subquery in a Where/Select lambda) is translated
        // as part of the outer query, which carries the tag.
        if (InsideExpressionTree(invocation, model))
        {
            return null;
        }

        ExpressionSyntax? source = QuerySource(invocation, method);
        return source is not null && IsTagged(source, model, [])
            ? null
            : $".{method.Name}()";
    }

    private static bool IsEfTagWith(InvocationExpressionSyntax invocation, SemanticModel model) =>
        model.GetSymbolInfo(invocation).Symbol is IMethodSymbol { Name: "TagWith" } method
        && (method.ReducedFrom ?? method).ContainingNamespace.ToDisplayString() == "Microsoft.EntityFrameworkCore";

    private static bool IsQueryExecution(InvocationExpressionSyntax invocation, SemanticModel model, out IMethodSymbol? method)
    {
        method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
        if (method is null)
        {
            return false;
        }

        IMethodSymbol definition = method.ReducedFrom ?? method;
        string type = definition.ContainingType.ToDisplayString();
        string ns = definition.ContainingNamespace.ToDisplayString();

        if (definition.ContainingType.OriginalDefinition.ToDisplayString() == "Microsoft.EntityFrameworkCore.DbSet<TEntity>")
        {
            return method.Name is "Find" or "FindAsync";
        }

        ITypeSymbol? sourceType = SourceType(invocation, method, model);
        if (sourceType is null || !IsQueryable(sourceType))
        {
            return false;
        }

        if (ns == "Microsoft.EntityFrameworkCore")
        {
            // EF's own operators that run the query: the async terminals, AsAsyncEnumerable,
            // ExecuteUpdate/ExecuteDelete and Load.
            return method.Name.EndsWith("Async", StringComparison.Ordinal)
                   || method.Name is "AsAsyncEnumerable" or "ExecuteUpdate" or "ExecuteDelete" or "Load";
        }

        if (type == "System.Linq.Queryable")
        {
            return !IsQueryable(method.ReturnType);
        }

        if (type == "System.Linq.Enumerable")
        {
            return EnumerableMaterialisers.Contains(method.Name);
        }

        return false;
    }

    private static ITypeSymbol? SourceType(InvocationExpressionSyntax invocation, IMethodSymbol method, SemanticModel model)
    {
        ExpressionSyntax? source = QuerySource(invocation, method);
        return source is null ? null : model.GetTypeInfo(source).Type;
    }

    // The expression the query operator is applied to: the receiver of an extension call
    // (query.ToListAsync()), or the first argument of a static one (Queryable.Count(query)).
    private static ExpressionSyntax? QuerySource(InvocationExpressionSyntax invocation, IMethodSymbol method)
    {
        if (method.ReducedFrom is not null && invocation.Expression is MemberAccessExpressionSyntax member)
        {
            return member.Expression;
        }

        if (method.IsStatic && invocation.ArgumentList.Arguments.Count > 0)
        {
            return invocation.ArgumentList.Arguments[0].Expression;
        }

        return invocation.Expression is MemberAccessExpressionSyntax instance ? instance.Expression : null;
    }

    private static bool IsQueryable(ITypeSymbol type) =>
        type.ToDisplayString() == "System.Linq.IQueryable"
        || type.OriginalDefinition.ToDisplayString() == "System.Linq.IQueryable<T>"
        || type.AllInterfaces.Any(i => i.ToDisplayString() == "System.Linq.IQueryable");

    private static bool InsideExpressionTree(SyntaxNode node, SemanticModel model)
    {
        foreach (LambdaExpressionSyntax lambda in node.Ancestors().OfType<LambdaExpressionSyntax>())
        {
            ITypeSymbol? converted = model.GetTypeInfo(lambda).ConvertedType;
            if (converted?.OriginalDefinition.ToDisplayString() == "System.Linq.Expressions.Expression<TDelegate>")
            {
                return true;
            }
        }

        return false;
    }

    // Whether the query an expression evaluates to has a TagWith applied anywhere along the way.
    private static bool IsTagged(ExpressionSyntax expression, SemanticModel model, HashSet<ISymbol> visited)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax p:
                return IsTagged(p.Expression, model, visited);
            case CastExpressionSyntax c:
                return IsTagged(c.Expression, model, visited);
            case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } s:
                return IsTagged(s.Operand, model, visited);
            case AwaitExpressionSyntax a:
                return IsTagged(a.Expression, model, visited);
            case ConditionalExpressionSyntax c:
                return IsTagged(c.WhenTrue, model, visited) && IsTagged(c.WhenFalse, model, visited);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.AsExpression } b:
                return IsTagged(b.Left, model, visited);
            case InvocationExpressionSyntax invocation:
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method)
                {
                    return false;
                }

                if (IsEfTagWith(invocation, model))
                {
                    return true;
                }

                // A helper of ours that builds and returns the query.
                if (method.DeclaringSyntaxReferences.Length > 0 && IsQueryable(method.ReturnType))
                {
                    // visited holds only the symbols on the current path, so recursion stops
                    // while the same helper or local can still be checked again from elsewhere
                    // (admin ? q : q.Where(...) reaches q twice).
                    if (!visited.Add(method.OriginalDefinition))
                    {
                        return false;
                    }

                    try
                    {
                        if (ReturnedQueriesTagged(method, model, visited))
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        visited.Remove(method.OriginalDefinition);
                    }
                }

                ExpressionSyntax? source = QuerySource(invocation, method);
                return source is not null && IsTagged(source, model, visited);
            }
            case MemberAccessExpressionSyntax or IdentifierNameSyntax:
            {
                ISymbol? symbol = model.GetSymbolInfo(expression).Symbol;
                return symbol is ILocalSymbol local && LocalTagged(local, expression, model, visited);
            }
            default:
                return false;
        }
    }

    // A query held in a local variable is tagged if any value assigned to it is (the usual shape
    // is var q = ctx.X.TagWith(...); then q = q.Where(...) in ifs).
    private static bool LocalTagged(ILocalSymbol local, SyntaxNode usage, SemanticModel model, HashSet<ISymbol> visited)
    {
        // The outermost member, so a lambda can see the enclosing method's locals.
        SyntaxNode? body = usage.Ancestors().LastOrDefault(a => a is MemberDeclarationSyntax and not BaseTypeDeclarationSyntax);
        if (body is null || !visited.Add(local))
        {
            return false;
        }

        try
        {
            bool initialised = body.DescendantNodes().OfType<VariableDeclaratorSyntax>().Any(declarator =>
                declarator.Initializer is not null
                && SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(declarator), local)
                && IsTagged(declarator.Initializer.Value, model, visited));

            return initialised || body.DescendantNodes().OfType<AssignmentExpressionSyntax>().Any(assignment =>
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(assignment.Left).Symbol, local)
                && IsTagged(assignment.Right, model, visited));
        }
        finally
        {
            visited.Remove(local);
        }
    }

    private static bool ReturnedQueriesTagged(IMethodSymbol method, SemanticModel callerModel, HashSet<ISymbol> visited)
    {
        foreach (SyntaxReference reference in method.DeclaringSyntaxReferences)
        {
            SyntaxNode declaration = reference.GetSyntax();
            SemanticModel model = callerModel.Compilation.GetSemanticModel(declaration.SyntaxTree);

            List<ExpressionSyntax> returned = declaration switch
            {
                MethodDeclarationSyntax { ExpressionBody: not null } m => [m.ExpressionBody.Expression],
                LocalFunctionStatementSyntax { ExpressionBody: not null } f => [f.ExpressionBody.Expression],
                _ => declaration.DescendantNodes()
                    .OfType<ReturnStatementSyntax>()
                    .Where(r => r.Expression is not null && !r.Ancestors().TakeWhile(a => a != declaration).Any(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                    .Select(r => r.Expression!)
                    .ToList()
            };

            if (returned.Count == 0 || !returned.All(r => IsTagged(r, model, visited)))
            {
                return false;
            }
        }

        return true;
    }

    // .razor @code blocks: Roslyn can't bind them without the Razor compiler, so check by name
    // that each statement running a query mentions TagWith.
    private static IEnumerable<string> RazorOffenders(string root)
    {
        foreach (string projectDir in ProjectDirs)
        {
            foreach (string path in SourceFiles(Path.Combine(root, projectDir), "*.razor"))
            {
                string text = File.ReadAllText(path);
                if (!text.Contains("DbContext", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (Match code in Regex.Matches(text, @"@code\s*\{"))
                {
                    string block = BalancedBlock(text, code.Index + code.Length - 1);
                    int blockLine = text[..code.Index].Count(c => c == '\n') + 1;
                    SyntaxTree tree = CSharpSyntaxTree.ParseText("class RazorCode " + block, new CSharpParseOptions(LanguageVersion.Preview));

                    foreach (InvocationExpressionSyntax invocation in tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        if (invocation.Expression is not MemberAccessExpressionSyntax member
                            || !RazorTerminals.Contains(member.Name.Identifier.Text))
                        {
                            continue;
                        }

                        SyntaxNode statement = invocation.Ancestors().FirstOrDefault(a => a is StatementSyntax) ?? invocation;
                        if (statement.ToString().Contains(".TagWith(", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        int line = blockLine + invocation.GetLocation().GetLineSpan().StartLinePosition.Line;
                        yield return $"{Path.GetRelativePath(root, path)}:{line} .{member.Name.Identifier.Text}()";
                    }
                }
            }
        }
    }

    private static string BalancedBlock(string text, int openBrace)
    {
        int depth = 0;
        for (int i = openBrace; i < text.Length; i++)
        {
            depth += text[i] switch { '{' => 1, '}' => -1, _ => 0 };
            if (depth == 0)
            {
                return text[openBrace..(i + 1)];
            }
        }

        return text[openBrace..];
    }

    // Newest copy only: obj/ can hold Debug and Release builds with the same usings.
    private static List<SyntaxTree> GlobalUsings(string projectDir)
    {
        string obj = Path.Combine(projectDir, "obj");
        string? newest = Directory.Exists(obj)
            ? Directory.EnumerateFiles(obj, "*.GlobalUsings.g.cs", SearchOption.AllDirectories)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault()
            : null;

        return newest is null
            ? []
            : [CSharpSyntaxTree.ParseText(File.ReadAllText(newest), new CSharpParseOptions(LanguageVersion.Preview), newest)];
    }

    private static IEnumerable<string> SourceFiles(string dir, string pattern) =>
        Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                        && !p.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}"));

    // Everything the test run itself loaded from: the framework plus every assembly in the test
    // output folder (which holds all four server projects). A project's own compiled assembly is
    // in the list too; Roslyn prefers the source copy of a type, and the compiled one supplies
    // what the scan can't see in source (Razor components, source-generated code).
    private static List<MetadataReference> References()
    {
        string trusted = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!;
        return trusted.Split(Path.PathSeparator)
            .Concat(Directory.EnumerateFiles(AppContext.BaseDirectory, "*.dll"))
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(IsManagedAssembly)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToList();
    }

    private static bool IsManagedAssembly(string path)
    {
        try
        {
            System.Reflection.AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException)
        {
            return false;
        }
    }

    private static string RepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LanyardApp.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Couldn't find LanyardApp.sln above the test output folder.");
    }
}
