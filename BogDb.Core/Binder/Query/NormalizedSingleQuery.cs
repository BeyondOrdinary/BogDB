using System.Collections.Generic;

namespace BogDb.Core.Binder;

/// <summary>
/// A single query after normalization: reading clauses + bound result.
/// Mirrors C++ NormalizedSingleQuery.
/// </summary>
public class NormalizedSingleQuery
{
    internal IReadOnlySet<string>? CallImports { get; set; }
    private readonly List<BoundQueryClause> _clauses = new();
    internal IReadOnlyList<BoundQueryClause> Clauses => _clauses;
    public BoundReturnClause? ReturnClause { get; private set; }

    public void AddReadingClause(BoundReadingClause clause) => _clauses.Add(clause);
    public void AddUpdatingClause(BoundUpdatingClause clause) => _clauses.Add(clause);
    public void SetReturnClause(BoundReturnClause clause) => ReturnClause = clause;

    public int GetNumReadingClauses() => _clauses.OfType<BoundReadingClause>().Count();
    public BoundReadingClause GetReadingClause(int idx) => _clauses.OfType<BoundReadingClause>().ElementAt(idx);
    public int GetNumUpdatingClauses() => _clauses.OfType<BoundUpdatingClause>().Count();
    public BoundUpdatingClause GetUpdatingClause(int idx) => _clauses.OfType<BoundUpdatingClause>().ElementAt(idx);
    public bool HasReturnClause() => ReturnClause != null;
}

public abstract class BoundQueryClause
{
    public Parser.ClauseType ClauseType { get; }
    protected BoundQueryClause(Parser.ClauseType type) { ClauseType = type; }
}

public abstract class BoundUpdatingClause : BoundQueryClause
{
    protected BoundUpdatingClause(Parser.ClauseType type) : base(type) { }
}

/// <summary>Base class for bound reading clauses.</summary>
public abstract class BoundReadingClause : BoundQueryClause
{
    protected BoundReadingClause(Parser.ClauseType type) : base(type) { }
}

public class BoundWithClause : BoundReadingClause
{
    public BoundProjectionBody ProjectionBody { get; }
    public Expression? WherePredicate { get; }

    public BoundWithClause(BoundProjectionBody body, Expression? wherePredicate) : base(Parser.ClauseType.WITH)
    {
        ProjectionBody = body;
        WherePredicate = wherePredicate;
    }
}

public class BoundUnwindClause : BoundReadingClause
{
    public Expression Expression { get; }
    public string Alias { get; }

    public BoundUnwindClause(Expression expression, string alias) : base(Parser.ClauseType.UNWIND)
    {
        Expression = expression;
        Alias = alias;
    }
}
