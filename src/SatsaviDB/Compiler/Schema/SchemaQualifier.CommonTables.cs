using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class SchemaQualifier
{
    private enum OrderingState { Visiting, Placed }

    private readonly List<CteDefinition> _openBodies = new();
    private readonly Dictionary<CteDefinition, HashSet<CteDefinition>> _readsFrom = new();
    private readonly HashSet<CteDefinition> _readByStatement = new();

    internal static void PrepareCommonTables(Statement statement, DatabaseSchema schema)
    {
        var qualifier = new SchemaQualifier(static _ => null, bindQualifiedColumns: false) { _shadowedCatalog = schema };
        switch (statement)
        {
            case ExplainStmt explain:
                PrepareCommonTables(explain.Inner, schema);
                break;
            case CreateTableStmt { IsView: false, AsSelect: { } select }:
                qualifier.VisitSelect(select);
                break;
            default:
                qualifier.Visit(statement);
                break;
        }
    }

    private void DeclareCtes(List<CteDefinition> definitions)
    {
        var names = definitions.ConvertAll(static cte => cte.Name);
        for (int i = 0; _shadowedCatalog != null && i < definitions.Count; i++)
        {
            string declaredName = names[i];
            if (names.FindIndex(other => SqlIdentifier.Equals(other, declaredName)) < i)
                throw new SatsaviException($"duplicate WITH table name: {declaredName}", ResultCode.Error);
            if (IsTaken(declaredName))
                definitions[i].Name = UnusedName(declaredName);
        }

        for (int i = 0; i < definitions.Count; i++)
            _ctes.Add((names[i], definitions[i], definitions));
    }

    private bool IsTaken(string name)
        => _shadowedCatalog!.SearchSchemaOf(name) != null ||
           _ctes.Exists(entry => SqlIdentifier.Equals(entry.Definition.Name, name));

    private string UnusedName(string name)
    {
        string candidate = name;
        do
            candidate += " (cte)";
        while (IsTaken(candidate));
        return candidate;
    }

    private void VisitBodies(List<CteDefinition> definitions)
    {
        foreach (var cte in definitions)
        {
            _openBodies.Add(cte);
            VisitSelect(cte.Body);
            _openBodies.RemoveAt(_openBodies.Count - 1);
        }
    }

    private void CloseCtes(int mark)
    {
        if (_shadowedCatalog != null)
        {
            var lists = new HashSet<List<CteDefinition>>();
            for (int i = mark; i < _ctes.Count; i++)
                lists.Add(_ctes[i].Siblings);
            foreach (var definitions in lists)
                KeepReadTablesInDependencyOrder(definitions);
        }
        _ctes.RemoveRange(mark, _ctes.Count - mark);
    }

    private CteDefinition? FindCte(string name)
    {
        for (int i = _ctes.Count - 1; i >= 0; i--)
        {
            if (SqlIdentifier.Equals(_ctes[i].Name, name))
                return _ctes[i].Definition;
        }
        return null;
    }

    private void ReadCommonTable(FromItem item, CteDefinition definition)
    {
        List<CteDefinition> siblings = _ctes.Find(entry => ReferenceEquals(entry.Definition, definition)).Siblings;
        if (!_openBodies.Exists(siblings.Contains))
            _readByStatement.Add(definition);
        foreach (CteDefinition reader in _openBodies)
        {
            if (!_readsFrom.TryGetValue(reader, out var sources))
                _readsFrom[reader] = sources = new HashSet<CteDefinition>();
            sources.Add(definition);
        }

        if (SqlIdentifier.Equals(item.TableName, definition.Name))
            return;
        item.Alias ??= item.TableName;
        item.TableName = definition.Name;
    }

    private void KeepReadTablesInDependencyOrder(List<CteDefinition> definitions)
    {
        var ordered = new List<CteDefinition>(definitions.Count);
        var states = new Dictionary<CteDefinition, OrderingState>();
        foreach (var cte in definitions)
        {
            if (_readByStatement.Contains(cte))
                Place(cte, definitions, states, ordered);
        }
        definitions.Clear();
        definitions.AddRange(ordered);
    }

    private void Place(
        CteDefinition cte, List<CteDefinition> siblings, Dictionary<CteDefinition, OrderingState> states, List<CteDefinition> ordered)
    {
        if (states.TryGetValue(cte, out OrderingState state))
        {
            if (state == OrderingState.Visiting)
                throw CircularReference(cte);
            return;
        }

        states[cte] = OrderingState.Visiting;
        if (_readsFrom.TryGetValue(cte, out var sources))
        {
            foreach (var sibling in siblings)
            {
                if (!sources.Contains(sibling))
                    continue;
                if (!ReferenceEquals(sibling, cte))
                    Place(sibling, siblings, states, ordered);
                else if (cte.Body.Prior == null)
                    throw CircularReference(cte);
            }
        }

        states[cte] = OrderingState.Placed;
        ordered.Add(cte);
    }

    private SatsaviException CircularReference(CteDefinition cte)
        => new($"circular reference: {_ctes.Find(entry => ReferenceEquals(entry.Definition, cte)).Name}", ResultCode.Error);
}
