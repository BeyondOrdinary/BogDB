using System.Collections.Generic;

namespace BogDb.Core.Parser;

/// <summary>
/// A single (non-union) Cypher query containing reading/updating clauses and an optional RETURN.
/// Mirrors C++ SingleQuery from parser/query/single_query.h
/// </summary>
public class SingleQuery
{
    private readonly List<QueryClause> _clauses = new();
    internal IReadOnlyList<QueryClause> Clauses => _clauses;
    private ReturnClause? _returnClause;

    public void AddReadingClause(ReadingClause clause) => _clauses.Add(clause);
    public void AddUpdatingClause(UpdatingClause clause) => _clauses.Add(clause);
    public void SetReturnClause(ReturnClause clause) => _returnClause = clause;

    public int GetNumReadingClauses() => _clauses.OfType<ReadingClause>().Count();
    public ReadingClause GetReadingClause(int idx) => _clauses.OfType<ReadingClause>().ElementAt(idx);
    public int GetNumUpdatingClauses() => _clauses.OfType<UpdatingClause>().Count();
    public UpdatingClause GetUpdatingClause(int idx) => _clauses.OfType<UpdatingClause>().ElementAt(idx);
    public bool HasReturnClause() => _returnClause != null;
    public ReturnClause GetReturnClause() => _returnClause!;
}

/// <summary>
/// A reading or updating clause in source order.
/// </summary>
public abstract class QueryClause
{
    public ClauseType ClauseType { get; }
    protected QueryClause(ClauseType type) { ClauseType = type; }
}

public abstract class UpdatingClause : QueryClause
{
    protected UpdatingClause(ClauseType type) : base(type) { }
}
