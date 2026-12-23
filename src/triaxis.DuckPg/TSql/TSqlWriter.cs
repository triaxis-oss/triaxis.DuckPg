using System.Globalization;
using System.Text;

namespace triaxis.DuckPg.TSql;

/// What the statement is being translated for: which schema `dbo` means, which `@parameters` were
/// declared, what the `@@variables` currently are, and who is asking -- a session's login name, or
/// the account duckpg itself runs as when nothing is connected.
sealed record TSqlContext(
    string Schema,
    IReadOnlyDictionary<string, string> Variables,
    IReadOnlySet<string> Parameters,
    string User,
    /// What each published table's columns are, by DuckDB type. A column reference is resolved
    /// against this where the dialects disagree about a type -- which is `bit`, and only there.
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? Tables = null,
    /// The scalar functions the schema declared, published as macros beside the tables. A call to
    /// one lands on the lake exactly as a table reference does; a call to anything else is left
    /// spelled as it was written, so DuckDB names what it could not find.
    IReadOnlySet<string>? Functions = null,
    /// Set while rendering one of those macros' own bodies, where `@parameter` is the macro's
    /// parameter -- an identifier -- rather than a value the caller bound.
    bool Macro = false,
    /// How many rows a table holds, for the tables held as tables and small enough to sort here
    /// rather than in DuckDB. Null where nothing is offered that, which is every lake but a
    /// materialized one.
    Func<string, long?>? Small = null,
    /// The last identity this session generated, which is what `SCOPE_IDENTITY()` and `@@IDENTITY`
    /// answer. The session's own, so one connection cannot read the key another was handed.
    decimal? Identity = null,
    /// The last identity generated for a table by anybody, which is what `IDENT_CURRENT` answers.
    Func<string, decimal?>? Identities = null,
    /// The merge to read in place of a table's name, for a lake that publishes no views. Null for
    /// every other lake, and for every name that is not one of its tables.
    Func<string, string?>? Inlined = null,
    /// Filled, when given, with the name of every table and declared function the statement
    /// resolves onto the lake -- what it would reach if it ran, read off the tree as it is rendered.
    ISet<string>? Reaches = null,
    /// The parameters the caller bound as a `bit`, since a parameter carries no type in the text.
    IReadOnlySet<string>? Bits = null);

/// Renders the parsed statement as DuckDB SQL. Every difference between the dialects is decided
/// here, on the tree, where the shape of the statement is known -- not on its text, where it is not.
sealed class TSqlWriter(TSqlContext context)
{
    readonly StringBuilder sql = new();

    /// Names a query defines for itself. A common table expression is a table only inside the
    /// query that declares it, so it must not be resolved against the lake's schema.
    readonly HashSet<string> defined = new(StringComparer.OrdinalIgnoreCase);

    /// What each name in scope is made of, innermost query last -- a column reference is resolved
    /// against these, and against nothing else. A derived table or a CTE contributes no columns, so
    /// a reference into one resolves to nothing and is rendered as it was written.
    readonly List<Dictionary<string, IReadOnlyDictionary<string, string>>> scopes = [];

    public static string Write(Statement statement, TSqlContext context)
    {
        var writer = new TSqlWriter(context);
        writer.Statement(statement);
        return writer.sql.ToString();
    }

    public static string Write(Expr expr, TSqlContext context)
    {
        var writer = new TSqlWriter(context);
        writer.Expression(expr);
        return writer.sql.ToString();
    }

    TSqlWriter Put(string text)
    {
        sql.Append(text);
        return this;
    }

    void Join<T>(IEnumerable<T> items, Action<T> write, string separator = ", ")
    {
        var first = true;
        foreach (var item in items)
        {
            if (!first) Put(separator);
            first = false;
            write(item);
        }
    }

    // ---- statements ------------------------------------------------------------------------------

    /// Procedures answered by doing nothing, because what they arrange a lake has already arranged.
    static readonly HashSet<string> Granted =
        new(StringComparer.OrdinalIgnoreCase) { "sp_getapplock", "sp_releaseapplock" };

    void Statement(Statement statement)
    {
        switch (statement)
        {
            case SelectStatement select:
                Query(select.Query);
                return;

            case ExplainStatement explain:
                Put(explain.Analyze ? "EXPLAIN ANALYZE " : "EXPLAIN ");
                Statement(explain.Inner);
                return;

            // The values are produced like any other query's; who they go to is the session's,
            // since a variable is the caller's and not the database's.
            case AssignStatement assign:
                Query(assign.Query);
                return;

            case SelectIntoStatement into:
                Put("CREATE TEMP TABLE ");
                TempTable(into.Target);
                Put(" AS ");
                Query(into.Query);
                return;

            case DropTableStatement drop:
                Put("DROP TABLE ");
                if (drop.IfExists) Put("IF EXISTS ");
                TempTable(drop.Target);
                return;

            case InsertStatement insert:
                Put("INSERT INTO ");
                Table(insert.Target);
                if (insert.Columns.Count > 0)
                {
                    Put(" (");
                    Join(insert.Columns, c => Put(Quote(c)));
                    Put(")");
                }
                if (insert.Output.Count > 0) { Returning(insert); return; }
                switch (insert.Source)
                {
                    case InsertValues values:
                        Put(" VALUES ");
                        Join(values.Rows, row => { Put("("); Join(row, Expression); Put(")"); });
                        return;
                    case InsertQuery query:
                        Put(" ");
                        Query(query.Query);
                        return;
                }
                return;

            case UpdateStatement update:
                Put("UPDATE ");
                Table(update.Target);
                if (update.Alias is not null) Put(" AS ").Put(Quote(update.Alias));
                Put(" SET ");
                Join(update.Assignments, a => { Put(Quote(a.Column)); Put(" = "); Expression(a.Value); });
                if (update.From is not null) { Put(" FROM "); Source(update.From); }
                if (update.Where is not null) { Put(" WHERE "); Expression(update.Where); }
                Limit(update.Top);
                Answers(update.Output);
                return;

            case DeleteStatement delete:
                Put("DELETE FROM ");
                Table(delete.Target);
                if (delete.Alias is not null) Put(" AS ").Put(Quote(delete.Alias));
                if (delete.From is not null) { Put(" USING "); Source(delete.From); }
                if (delete.Where is not null) { Put(" WHERE "); Expression(delete.Where); }
                Limit(delete.Top);
                Answers(delete.Output);
                return;

            // The gateway already treats these as no-ops; rendering them keeps one path for
            // everything a client sends.
            case SetOptionStatement option:
                Put("SET ").Put(option.Option);
                return;

            // An application lock serializes a caller against the other connections of a shared
            // database, and a lake is not one: it serves the application that owns its files. The
            // exclusion asked for is already there, so granting it is rendering nothing -- the
            // empty statement is the gateway's no-op, and a batched EXEC carries no result anyway.
            case ExecuteStatement execute when Granted.Contains(execute.Procedure.Table.Text):
                return;

            // What SqlBulkCopy asks before a bulk load: each destination column's collation, one
            // row per column in SELECT * order -- the client reads the rowset by column ordinal
            // and refuses an empty one. Every column duckpg puts on the wire is Unicode under the
            // one collation the login advertised, so the collations themselves are null; the row
            // count is what has to be true.
            case ExecuteStatement execute
                when execute.Procedure.Table.Text.Equals("sp_tablecollations_100", StringComparison.OrdinalIgnoreCase):
            {
                if (execute.Arguments is not [{ Value: Literal { Kind: LiteralKind.String } literal }])
                    throw new TSqlException("sp_tablecollations_100 takes the name of a table, written as a string", 0);

                var table = SqlText.LastPart(literal.Text);

                // An inlined lake put nothing in `information_schema`, so the columns are asked of
                // the merge itself -- which is the same list in the same order, and the one the
                // client is about to be sent rows in either way.
                if (context.Inlined?.Invoke(table) is { } merge)
                {
                    Put("SELECT row_number() OVER ()::INT AS colid, column_name AS name, " +
                        "NULL::BLOB AS tds_collation, NULL::VARCHAR AS collation_name FROM (DESCRIBE ")
                        .Put(merge).Put(")");
                    return;
                }

                Put("SELECT ordinal_position::INT AS colid, column_name AS name, NULL::BLOB AS tds_collation, " +
                    "NULL::VARCHAR AS collation_name FROM information_schema.columns WHERE table_schema = ")
                    .Put(SqlText.Literal(context.Schema))
                    .Put(" AND lower(table_name) = lower(").Put(SqlText.Literal(table))
                    .Put(") ORDER BY ordinal_position");
                return;
            }

            case ExecuteStatement execute:
                throw new TSqlException($"stored procedure {execute.Procedure.Table.Text} is not supported", 0);

            case TransactionStatement transaction:
                Put(transaction.Action switch
                {
                    TransactionAction.Begin => "BEGIN TRANSACTION",
                    TransactionAction.Commit => "COMMIT",

                    // Rolling back to a savepoint keeps what the transaction did before it and
                    // discards the rest. DuckDB has no savepoints, and half a transaction cannot be
                    // made out of the two things it does have -- so the caller is told, rather than
                    // silently handed the half it did not ask for.
                    TransactionAction.Rollback when transaction.Name is not null =>
                        throw new TSqlException(
                            $"ROLLBACK TRANSACTION {transaction.Name} cannot be honoured: there is no savepoint to " +
                            "roll back to, and keeping the rest of the transaction would keep writes meant to go", 0),

                    TransactionAction.Rollback => "ROLLBACK",

                    // Marking a point to return to costs nothing while returning to it is refused:
                    // a transaction that reaches its COMMIT passed the savepoint without needing it.
                    _ => "",
                });
                return;

            default:
                throw new TSqlException($"cannot render {statement.GetType().Name}", 0);
        }
    }

    /// An insert asked what it made of each row. The rows are projected under the target's own
    /// column names and the answer is a `RETURNING` over them, which is the shape the gateway
    /// materializes: it fills in what the store generates and answers from the rows it wrote.
    /// Written flat, this is one statement short of legal -- the target is where the missing column
    /// comes from, and only the catalog knows whether anything fills it.
    void Returning(InsertStatement insert)
    {
        if (insert.Columns.Count == 0)
            throw new TSqlException("an INSERT with OUTPUT has to name the columns it writes", 0);

        List<Expr> values;
        TableSource source;

        switch (insert.Source)
        {
            // The rows have to stand where a table does, so that what was written can be read back
            // off them rather than out of the statement.
            case InsertValues rows:
                source = new DerivedTableSource(new Query([], new ValuesBody(rows.Rows), [], null, null),
                                                new Name("_rows", true), insert.Columns);
                values = [.. insert.Columns.Select(c => (Expr)new ColumnRef([c]))];
                break;

            case InsertQuery { Query: { With.Count: 0, OrderBy.Count: 0, Offset: null, Fetch: null,
                                        Body: SelectBody { Distinct: false, Top: null, Where: null,
                                                           GroupBy.Count: 0, Having: null,
                                                           From: { } from } body } }:
                source = from;
                values = [.. body.Items.Select(item => item.Expr)];
                break;

            default:
                throw new TSqlException("OUTPUT is supported over the rows a statement lists, " +
                                        "not over a query it reads them from", 0);
        }

        if (values.Count != insert.Columns.Count)
            throw new TSqlException("the INSERT names a different number of columns than values", 0);

        Put(" SELECT ");
        Join(Enumerable.Range(0, values.Count), i =>
        {
            Expression(values[i]);
            Put(" AS ").Put(Quote(insert.Columns[i]));
        });

        Put(" FROM ");
        Source(source);

        Answers(insert.Output);
    }

    /// How many rows a write may touch. Neither dialect has a place for it -- SQL Server puts it
    /// before the target and DuckDB has no `DELETE ... LIMIT` at all -- so it is written where a
    /// limit goes and taken off again by the gateway, which is the only thing that knows what one
    /// row of a lake's table is. `PERCENT` is carried through rather than counted here: what it is a
    /// share of is the rows the write is about to touch, which is a query the gateway builds.
    void Limit(RowLimit? top)
    {
        if (top is null) return;

        Put(" LIMIT ");
        Expression(top.Count is ParenExpr paren ? paren.Inner : top.Count);
        if (top.Percent) Put(" PERCENT");
    }

    /// What a statement was asked to hand back, which DuckDB spells `RETURNING`. A lake answers it
    /// off the rows it wrote rather than out of the target, so the gateway takes this clause apart
    /// again -- but a statement it does not rewrite is left one DuckDB can run as it stands.
    void Answers(List<OutputItem> output)
    {
        if (output.Count == 0) return;

        Put(" RETURNING ");
        Join(output, item =>
        {
            Expression(item.Value);
            if (item.Alias is not null) Put(" AS ").Put(Quote(item.Alias));
        });
    }

    // ---- queries ---------------------------------------------------------------------------------

    void Query(Query query)
    {
        var scope = query.With.Select(cte => cte.Name.Text).Where(defined.Add).ToList();

        if (query.With.Count > 0)
        {
            Put("WITH ");
            Join(query.With, cte =>
            {
                Put(Quote(cte.Name));
                if (cte.Columns.Count > 0) { Put(" ("); Join(cte.Columns, c => Put(Quote(c))); Put(")"); }
                Put(" AS (");
                Query(cte.Query);
                Put(")");
            });
            Put(" ");
        }

        var start = sql.Length;
        Body(query.Body);
        var body = sql.ToString(start, sql.Length - start);

        if (query.OrderBy.Count > 0)
        {
            Put(" ORDER BY ");
            Join(query.OrderBy, Order);
        }

        // TOP and OFFSET/FETCH are the same idea said twice; DuckDB says it once.
        var top = (query.Body as SelectBody)?.Top;
        if (top is not null && query.Fetch is not null)
            throw new TSqlException("TOP and FETCH cannot both limit one query", 0);

        if (query.Fetch is not null) { Put(" LIMIT "); Expression(query.Fetch); }
        else if (top is not null && (query.Body as SelectBody)!.TopPercent) Percent(top, body);
        else if (top is not null) { Put(" LIMIT "); Expression(top is ParenExpr paren ? paren.Inner : top); }

        if (query.Offset is not null) { Put(" OFFSET "); Expression(query.Offset); }

        foreach (var name in scope) defined.Remove(name);
    }

    /// `TOP n PERCENT` is a count of rows, rounded up, so it takes counting them: 1 percent of a
    /// hundred and one rows is two, and of anything at all it is at least one. DuckDB's own
    /// `LIMIT n%` rounds the other way and answers nothing for a small enough share, which is a
    /// different statement wearing the same words. The body is counted rather than re-rendered --
    /// it is the text just written, so a CTE it reads is still in scope where it is read again.
    void Percent(Expr percent, string body)
    {
        Put(" LIMIT (SELECT CAST(CEIL(count(*) * ");
        Expression(percent is ParenExpr paren ? paren.Inner : percent);
        Put(" / 100.0) AS BIGINT) FROM (").Put(body).Put(") AS \"_percent\")");
    }

    /// SQL Server orders a null below every value -- first ascending, last descending -- where
    /// DuckDB's `default_null_order` puts it last either way. Said on the term rather than left to
    /// that setting, which is the database's and not a session's: the other front door is
    /// PostgreSQL's, whose answer differs again.
    void Order(OrderTerm term)
    {
        Expression(term.Expr);
        Put(term.Descending ? " DESC NULLS LAST" : " NULLS FIRST");
    }

    void Body(QueryBody body)
    {
        switch (body)
        {
            case SelectBody select:
                // Lifted off by the statement that owns it, so one here is an INTO in a subquery,
                // a set operation or a CTE -- places that have nowhere to put a table.
                if (select.Into is { } into)
                    throw new TSqlException($"SELECT ... INTO {into.Table.Text} is a statement of its own", 0);

                // The items are written before the FROM clause and refer to it, so what it binds is
                // worked out first.
                Scope(select.From);
                Put("SELECT ");
                if (select.Distinct) Put("DISTINCT ");
                Join(select.Items, item =>
                {
                    Expression(item.Expr);
                    if (item.Alias is not null) Put(" AS ").Put(Quote(item.Alias));
                });
                if (select.From is not null) { Put(" FROM "); Source(select.From); }
                if (select.Where is not null) { Put(" WHERE "); Expression(select.Where); }
                if (select.GroupBy.Count > 0) { Put(" GROUP BY "); Join(select.GroupBy, Expression); }
                if (select.Having is not null) { Put(" HAVING "); Expression(select.Having); }
                scopes.RemoveAt(scopes.Count - 1);
                return;

            // The tree is the grouping, so an operand the words alone would regroup keeps its
            // parentheses: a left operand binding looser than its parent, and a right one binding
            // no tighter -- EXCEPT is not associative, and a right-nested operand only exists
            // because the statement wrote the parentheses.
            case SetOperationBody set:
                Operand(set.Left, parens: set.Left is SetOperationBody l && Rank(l) < Rank(set));
                Put($" {set.Operator}{(set.All ? " ALL" : "")} ");
                Operand(set.Right, parens: set.Right is SetOperationBody r && Rank(r) <= Rank(set));
                return;

            case ValuesBody values:
                Put("VALUES ");
                Join(values.Rows, row => { Put("("); Join(row, Expression); Put(")"); });
                return;
        }
    }

    static int Rank(SetOperationBody set) => set.Operator == "INTERSECT" ? 2 : 1;

    void Operand(QueryBody body, bool parens)
    {
        if (parens) Put("(");
        Body(body);
        if (parens) Put(")");
    }

    /// What a FROM clause puts in scope, by the name a column reference would use for it.
    void Scope(TableSource? from)
    {
        var scope = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Bind(from, scope);
        scopes.Add(scope);
    }

    void Bind(TableSource? from, Dictionary<string, IReadOnlyDictionary<string, string>> scope)
    {
        switch (from)
        {
            case JoinSource join:
                Bind(join.Left, scope);
                Bind(join.Right, scope);
                return;

            case NamedTableSource named when context.Tables?.TryGetValue(named.Name.Table.Text, out var columns) == true:
                scope[(named.Alias ?? named.Name.Table).Text] = columns;
                return;
        }
    }

    /// The DuckDB type of what a column reference names, or null when nothing in scope says. A
    /// qualified reference is looked up under its qualifier; a bare one has to be unambiguous, since
    /// a name two tables both carry is a name neither of them settles.
    string? TypeOf(Expr expr)
    {
        if (expr is ParenExpr paren) return TypeOf(paren.Inner);
        if (expr is not ColumnRef { Parts: [.., var column] } reference) return null;

        for (var depth = scopes.Count - 1; depth >= 0; depth--)
        {
            if (reference.Parts.Count > 1)
            {
                if (scopes[depth].TryGetValue(reference.Parts[^2].Text, out var qualified))
                    return qualified.GetValueOrDefault(column.Text);
                continue;
            }

            var found = scopes[depth].Values.Where(t => t.ContainsKey(column.Text)).ToList();
            if (found.Count == 1) return found[0][column.Text];
            if (found.Count > 1) return null;
        }

        return null;
    }

    /// Whether T-SQL would type the expression a `bit`.
    bool Bit(Expr expr) => expr switch
    {
        ParenExpr paren => Bit(paren.Inner),
        CastExpr cast => TypeName(cast.Type) == "BOOLEAN",
        ConvertExpr convert => TypeName(convert.Type) == "BOOLEAN",
        UnaryExpr { Operator: "~" } unary => Bit(unary.Operand),
        BinaryExpr binary when Bitwise.Contains(binary.Operator) => Bit(binary.Left) && Bit(binary.Right),
        VariableRef { System: false } variable => context.Bits?.Contains(variable.Name) == true,
        _ => TypeOf(expr) == "BOOLEAN",
    };

    /// Whether T-SQL would type the expression a `datetimeoffset`.
    bool Offset(Expr expr) => expr switch
    {
        ParenExpr paren => Offset(paren.Inner),
        AtTimeZoneExpr => true,
        CastExpr cast => TypeName(cast.Type) == "TIMESTAMPTZ",
        ConvertExpr convert => TypeName(convert.Type) == "TIMESTAMPTZ",
        FunctionCall { Name: [var name] } => name.Text.Equals("datetimeoffsetfromparts", StringComparison.OrdinalIgnoreCase),
        _ => TypeOf(expr) is "TIMESTAMPTZ" or "TIMESTAMP WITH TIME ZONE",
    };

    void Zoned(Expr zone, Expr value)
    {
        Put("timezone(duckpg_zone(");
        Expression(zone);
        Put("), ");
        Expression(value);
        Put(")");
    }

    /// A `datetimeoffset` cast to a type without an offset keeps its wall clock, which a TIMESTAMPTZ
    /// no longer has -- except straight off `AT TIME ZONE`, where the zone is still in the tree.
    void Cast(Expr value, TypeRef type)
    {
        var name = TypeName(type);
        Put("CAST(");
        if (Unwrapped(value) is AtTimeZoneExpr zoned && name is "TIMESTAMP" or "DATE" or "TIME")
            Zoned(zoned.Zone, Offset(zoned.Value) ? zoned.Value : value);
        else
            Expression(value);
        Put(" AS ").Put(name).Put(")");
    }

    static Expr Unwrapped(Expr expr) => expr is ParenExpr paren ? Unwrapped(paren.Inner) : expr;

    /// T-SQL converts a `bit` to an integer to do arithmetic with it; DuckDB's BOOLEAN does no such
    /// thing, and says so rather than guessing. The conversion is written only where the expression is
    /// known to be a bit, because a `CASE WHEN` around anything else would take a number for a truth
    /// value and answer 1.
    void Operand(Expr expr)
    {
        if (!Bit(expr)) { Expression(expr); return; }

        Put("CAST(");
        Expression(expr);
        Put(" AS INTEGER)");
    }

    // ---- table sources ---------------------------------------------------------------------------

    void Source(TableSource source)
    {
        switch (source)
        {
            case NamedTableSource named:
                Scan(named.Name, named.Alias);
                return;

            case DerivedTableSource derived:
                Put("(");
                Query(derived.Query);
                Put(")");
                if (derived.Alias is not null) Put(" AS ").Put(Quote(derived.Alias));
                if (derived.Columns.Count > 0) { Put(" ("); Join(derived.Columns, c => Put(Quote(c))); Put(")"); }
                return;

            case OpenJsonSource openJson:
                OpenJson(openJson);
                return;

            case FunctionTableSource function:
                Expression(function.Call);
                if (function.Alias is not null) Put(" AS ").Put(Quote(function.Alias));
                if (function.Columns.Count > 0) { Put(" ("); Join(function.Columns, c => Put(Quote(c))); Put(")"); }
                return;

            case JoinSource join:
                Source(join.Left);
                Put(join.Kind switch
                {
                    JoinKind.Inner => " INNER JOIN ",
                    JoinKind.Left => " LEFT JOIN ",
                    JoinKind.Right => " RIGHT JOIN ",
                    JoinKind.Full => " FULL JOIN ",
                    _ => " CROSS JOIN ",
                });
                // A join under a join keeps its own ON with it, which parentheses say plainly --
                // written flat, the conditions would close in an order the reader has to work out.
                if (join.Right is JoinSource) { Put("("); Source(join.Right); Put(")"); }
                else Source(join.Right);
                if (join.On is not null) { Put(" ON "); Expression(join.On); }
                return;
        }
    }

    /// A column can carry the same qualification a table does -- LLBLGen writes
    /// `[dbo].[Orders].[OrderID]` -- and the qualifier has to follow the table to the lake's
    /// schema, or it names a table that is not the one in the FROM clause.
    void Column(List<Name> parts)
    {
        if (parts.Count < 3)
        {
            Join(parts, part => Put(Quote(part)), ".");
            return;
        }

        Qualifier(parts[..^1]);
        Put(".").Put(Quote(parts[^1]));
    }

    void Qualifier(List<Name> parts)
    {
        if (parts.Count < 2) { Join(parts, part => Put(Quote(part)), "."); return; }

        var name = new TableName(parts);
        // An inlined table is a subquery carrying its own name, so that is what qualifies its
        // columns -- the schema in front of it would name a relation this lake never published.
        if (Inlined(name) is not null) Put(Quote(name.Table));
        else Table(name);
    }

    /// A table in a FROM clause. Where the lake publishes no view for it, the merge goes in as a
    /// subquery under the name the statement gave it -- or the table's own, which is what a column
    /// the statement qualifies has to find.
    void Scan(TableName name, Name? alias)
    {
        if (Inlined(name) is { } merge) Put("(").Put(merge).Put(") AS ").Put(Quote(alias ?? name.Table));
        else
        {
            Table(name);
            if (alias is not null) Put(" AS ").Put(Quote(alias));
        }
    }

    /// The merge to read instead of this name, or null where the name is the answer. Only ever a
    /// table the lake publishes: a CTE, a temporary table and a name qualified with somebody else's
    /// schema are all resolved by DuckDB exactly as they were written.
    string? Inlined(TableName name)
    {
        if (context.Inlined is null) return null;
        if (name.Parts.Count == 1 && (defined.Contains(name.Table.Text) || Temporary(name))) return null;
        if (name.Schema is { } schema && !schema.Text.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            && !schema.Text.Equals(context.Schema, StringComparison.OrdinalIgnoreCase)) return null;

        return context.Inlined(name.Table.Text);
    }

    /// A client says `dbo.orders`, or `[app].[dbo].[orders]`, and means the one table the lake
    /// publishes. The database part names the server it came from, which is this one.
    void Table(TableName name)
    {
        if (name.Parts.Count == 1 && (defined.Contains(name.Table.Text) || Temporary(name)))
        {
            Put(Quote(name.Table));
            return;
        }

        var schema = name.Schema;
        var resolved = schema is null || schema.Text.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            ? context.Schema
            : schema.Text;

        if (resolved.Equals(context.Schema, StringComparison.OrdinalIgnoreCase)) context.Reaches?.Add(name.Table.Text);
        Put(SqlText.Quote(resolved)).Put(".").Put(Quote(name.Table));
    }

    /// A style says what the text on the other side of the conversion looks like, and the styles are
    /// .NET's date formats by another name -- so the conversion is one duckpg does in .NET rather
    /// than an expression built out of DuckDB's own formatting. Which direction it goes is the type
    /// being converted to: text out of a date, or a date out of text.
    void Styled(ConvertExpr convert)
    {
        var type = TypeName(convert.Type);
        if (type is not ("VARCHAR" or "TIMESTAMP" or "DATE" or "TIME"))
            throw new TSqlException($"CONVERT to {convert.Type.Name} takes no style: a style says what a " +
                                    "date looks like written down, and nothing else has one", 0);

        // Coming back as a date, the format is read into a timestamp and then narrowed to whatever
        // was asked for -- the style describes the text either way.
        if (type != "VARCHAR") Put("CAST(");
        Put(type == "VARCHAR" ? "duckpg_convert_to_text(" : "duckpg_convert_from_text(");
        Expression(convert.Value);
        Put(", CAST(");
        Expression(convert.Style!);
        Put(" AS INTEGER))");
        if (type != "VARCHAR") Put($" AS {type})");
    }

    /// `#t` is a temporary table, and DuckDB's belong to a connection exactly as SQL Server's
    /// belong to a session -- so it needs no schema and must not be given the lake's. `##t` is a
    /// different promise: a global temporary table is one another connection can see, and there is
    /// nothing here to share it with.
    static bool Temporary(TableName name)
    {
        if (name.Parts.Count != 1 || !name.Table.Text.StartsWith('#')) return false;
        if (name.Table.Text.StartsWith("##"))
            throw new TSqlException($"global temporary table {name.Table.Text} is not supported", 0);
        return true;
    }

    /// Where a statement makes or unmakes a table, rather than reads one. The lake's own tables are
    /// files: what is in them is a layer's business, and that they exist at all is the config's.
    void TempTable(TableName name)
    {
        if (!Temporary(name))
            throw new TSqlException($"{name.Table.Text} is not a temporary table, " +
                                    "and a lake's tables are the files under it", 0);
        Put(Quote(name.Table));
    }

    /// OPENJSON is a derived table here, and its columns are projected rather than resolved: a
    /// reference to `f.value` is then an ordinary column of a subquery, with nothing left to
    /// rewrite where it is used. Each element of the array comes out of `unnest`, and each declared
    /// column is the path it names, cast to the type it declares -- `$` being the element itself,
    /// and a column with no path meaning its own name.
    void OpenJson(OpenJsonSource source)
    {
        Put("(SELECT ");

        if (source.Schema.Count == 0)
        {
            // SQL Server's own shape: the index, the element as text, and a code for what it is.
            Put("\"key\", \"value\", CASE \"type\" WHEN 'NULL' THEN 0 WHEN 'VARCHAR' THEN 1 " +
                "WHEN 'BOOLEAN' THEN 3 WHEN 'ARRAY' THEN 4 WHEN 'OBJECT' THEN 5 ELSE 2 END AS \"type\" " +
                "FROM json_each(");
            Document(source);
            Put(")");
        }
        else
        {
            Join(source.Schema, column =>
            {
                Put("CAST(\"__element\" ->> ").Put(SqlText.Literal(column.Path ?? "$." + column.Name.Text));
                Put(" AS ").Put(TypeName(column.Type)).Put(") AS ").Put(Quote(column.Name));
            });

            Put(" FROM (SELECT unnest(from_json(");
            Document(source);
            Put(", '[\"JSON\"]')) AS \"__element\")");
        }

        Put(")");
        if (source.Alias is not null) Put(" AS ").Put(Quote(source.Alias));
    }

    /// The document itself, or the part of it a second argument points at.
    void Document(OpenJsonSource source)
    {
        Put("CAST(");
        Expression(source.Json);
        Put(" AS JSON)");

        if (source.Path is null) return;
        Put(" -> ");
        Expression(source.Path);
    }

    // ---- expressions -----------------------------------------------------------------------------

    void Expression(Expr expr)
    {
        switch (expr)
        {
            case Literal literal:
                Put(literal.Kind switch
                {
                    LiteralKind.Number => literal.Text,
                    LiteralKind.String => SqlText.Literal(literal.Text),
                    LiteralKind.Binary => $"from_hex({SqlText.Literal(literal.Text)})",
                    LiteralKind.Null => "NULL",
                    LiteralKind.True => "TRUE",
                    _ => "FALSE",
                });
                return;

            case ColumnRef column:
                Column(column.Parts);
                return;

            case StarRef star:
                if (star.Qualifier.Count > 0) { Qualifier(star.Qualifier); Put("."); }
                Put("*");
                return;

            case VariableRef variable:
                Put(Variable(variable));
                return;

            case ParenExpr paren:
                Put("(");
                Expression(paren.Inner);
                Put(")");
                return;

            // Parenthesized, since DuckDB ranks `~` below `+`; and DuckDB has no `~` over a BOOLEAN.
            case UnaryExpr { Operator: "~" } unary:
                Put(Bit(unary.Operand) ? "(NOT " : "(~");
                Expression(unary.Operand);
                Put(")");
                return;

            case UnaryExpr unary:
                Put(unary.Operator == "NOT" ? "NOT " : unary.Operator);
                Expression(unary.Operand);
                return;

            case BinaryExpr binary:
                Binary(binary);
                return;

            case CaseExpr caseExpr:
                Put("CASE");
                if (caseExpr.Operand is not null) { Put(" "); Expression(caseExpr.Operand); }
                foreach (var (when, then) in caseExpr.Branches)
                {
                    Put(" WHEN ");
                    Expression(when);
                    Put(" THEN ");
                    Expression(then);
                }
                if (caseExpr.Else is not null) { Put(" ELSE "); Expression(caseExpr.Else); }
                Put(" END");
                return;

            case CastExpr cast:
                Cast(cast.Value, cast.Type);
                return;

            case ConvertExpr convert:
                if (convert.Style is not null) { Styled(convert); return; }
                Cast(convert.Value, convert.Type);
                return;

            // On a value with an offset the instant does not move, and a TIMESTAMPTZ is only the
            // instant; the zone it was moved to is read back by `Cast`. A null zone is still a null.
            case AtTimeZoneExpr zoned when Offset(zoned.Value):
                Put("CASE WHEN duckpg_zone(");
                Expression(zoned.Zone);
                Put(") IS NULL THEN NULL ELSE ");
                Expression(zoned.Value);
                Put(" END");
                return;

            case AtTimeZoneExpr zoned:
                Zoned(zoned.Zone, zoned.Value);
                return;

            case InExpr inExpr:
                Expression(inExpr.Value);
                Put(inExpr.Negated ? " NOT IN (" : " IN (");
                if (inExpr.Subquery is not null) Query(inExpr.Subquery);
                else Join(inExpr.Items, Expression);
                Put(")");
                return;

            case BetweenExpr between:
                Expression(between.Value);
                Put(between.Negated ? " NOT BETWEEN " : " BETWEEN ");
                Expression(between.Low);
                Put(" AND ");
                Expression(between.High);
                return;

            case LikeExpr like:
                Expression(like.Value);
                Put(like.Negated ? " NOT LIKE " : " LIKE ");
                Expression(like.Pattern);
                if (like.Escape is not null) { Put(" ESCAPE "); Expression(like.Escape); }
                return;

            case IsNullExpr isNull:
                Expression(isNull.Value);
                Put(isNull.Negated ? " IS NOT NULL" : " IS NULL");
                return;

            case ExistsExpr exists:
                Put("EXISTS (");
                Query(exists.Query);
                Put(")");
                return;

            case SubqueryExpr subquery:
                Put("(");
                Query(subquery.Query);
                Put(")");
                return;

            case FunctionCall call:
                Function(call);
                return;

            default:
                throw new TSqlException($"cannot render {expr.GetType().Name}", 0);
        }
    }

    /// T-SQL spells string concatenation `+`, which in DuckDB is arithmetic. Only where one side is
    /// provably text does this become `||` -- guessing on the rest would turn `1 + 2` into `'12'`.
    /// The operators a `bit` is converted for. Everything else a `bit` reaches -- a comparison,
    /// an aggregate, a CASE -- DuckDB already answers the way SQL Server does.
    static readonly HashSet<string> Arithmetic = ["+", "-", "*", "/", "%"];

    static readonly HashSet<string> Bitwise = ["&", "|", "^"];

    void Binary(BinaryExpr binary)
    {
        if (Bitwise.Contains(binary.Operator)) { BitwiseBinary(binary); return; }

        var text = binary.Operator == "+" && (Textual(binary.Left) || Textual(binary.Right));
        var op = text ? "||" : binary.Operator;

        // Arithmetic is the one place the two dialects disagree about what a `bit` is: SQL Server
        // converts it to an integer, and DuckDB refuses the operator outright.
        Action<Expr> operand = !text && Arithmetic.Contains(binary.Operator) ? Operand : Expression;

        operand(binary.Left);
        Put($" {op} ");
        operand(binary.Right);
    }

    /// The operator is always parenthesized, since T-SQL ranks it with `+` and DuckDB below it, and
    /// `^` is DuckDB's power. Over two bits T-SQL answers a bit, which the integer result is cast back
    /// to -- a null still propagates, where `AND` would answer false for one.
    void BitwiseBinary(BinaryExpr binary)
    {
        var bits = Bit(binary.Left) && Bit(binary.Right);
        var (open, separator) = binary.Operator == "^" ? ("xor(", ", ") : ("(", $" {binary.Operator} ");

        if (bits) Put("CAST(");
        Put(open);
        Operand(binary.Left);
        Put(separator);
        Operand(binary.Right);
        Put(")");
        if (bits) Put(" AS BOOLEAN)");
    }

    static readonly HashSet<string> TextFunctions = new(StringComparer.OrdinalIgnoreCase)
    {
        "substring", "upper", "lower", "ltrim", "rtrim", "trim", "concat", "replace", "left", "right",
        "str", "format", "stuff", "reverse", "space",
    };

    static bool Textual(Expr expr) => expr switch
    {
        Literal { Kind: LiteralKind.String } => true,
        ParenExpr paren => Textual(paren.Inner),
        BinaryExpr { Operator: "+" } binary => Textual(binary.Left) || Textual(binary.Right),
        CastExpr cast => cast.Type.Name.Contains("char", StringComparison.OrdinalIgnoreCase)
                         || cast.Type.Name.Contains("text", StringComparison.OrdinalIgnoreCase),
        FunctionCall { Name.Count: 1 } call => TextFunctions.Contains(call.Name[0].Text),
        _ => false,
    };

    /// A scalar function the schema declared, resolved the way a table of the same schema is: `dbo`
    /// means the lake. Nothing else is touched -- a name this does not know is DuckDB's to complain
    /// about, and it complains better about the name that was actually written.
    string? Declared(List<Name> name)
    {
        if (context.Functions is null || name is not [{ } schema, { } function]) return null;
        if (!context.Functions.Contains(function.Text)) return null;

        var resolved = schema.Text.Equals("dbo", StringComparison.OrdinalIgnoreCase)
            ? context.Schema
            : schema.Text;
        context.Reaches?.Add(function.Text);
        return SqlText.Quote(resolved) + "." + SqlText.Quote(function.Text);
    }

    /// All three ways of asking for a generated key answer `numeric(38,0)` in SQL Server, whatever
    /// the column itself was declared as -- so the value is written as one rather than as the number
    /// it happens to be, and never having generated one is a null rather than a zero.
    static string Numeric(decimal? value) =>
        $"CAST({value?.ToString(CultureInfo.InvariantCulture) ?? "NULL"} AS DECIMAL(38,0))";

    /// The table `IDENT_CURRENT` is asked about, which is written as a string and may be qualified.
    /// Only the table's own name is kept: what schema means here is the lake's, and it is the only
    /// one a key was generated in.
    static string Named(Expr argument) => argument switch
    {
        Literal { Kind: LiteralKind.String, Text: var text } => SqlText.LastPart(text),
        _ => throw new TSqlException("IDENT_CURRENT takes the name of a table, written as a string", 0),
    };

    string Variable(VariableRef variable)
    {
        if (!variable.System)
            return context.Parameters.Contains(variable.Name)
                ? context.Macro ? SqlText.Quote(variable.Name) : "$" + SqlText.Parameter(variable.Name)
                : throw new TSqlException($"undeclared variable @{variable.Name}", 0);

        // `@@IDENTITY` is `SCOPE_IDENTITY()` without the scope, and without triggers there is no
        // scope to tell the two apart -- so one remembered value answers both.
        if (variable.Name.Equals("identity", StringComparison.OrdinalIgnoreCase)) return Numeric(context.Identity);

        return context.Variables.TryGetValue(variable.Name, out var value)
            ? value
            : throw new TSqlException($"unsupported session value @@{variable.Name}", 0);
    }

    void Function(FunctionCall call)
    {
        if (call.Name.Count == 1 && Rewritten(call)) return;

        // DuckDB has one count and it is a BIGINT. SQL Server has two: COUNT, which is an `int`,
        // and COUNT_BIG, which is not -- so an application that casts what COUNT returns to `int`
        // throws on a lake where it would not on a database. The cast goes around the window
        // clause too, since a counted window is just as much an `int`.
        var counting = call.Name is [{ Quoted: false } only] ? only.Text.ToLowerInvariant() : "";
        var narrow = counting == "count";

        if (narrow) Put("CAST(");

        // A function name is not an identifier to be quoted: `"COUNT"` is a column called COUNT.
        if (counting == "count_big") Put("count");
        else if (Declared(call.Name) is { } declared) Put(declared);
        else Join(call.Name, part => Put(part.Quoted ? Quote(part) : part.Text), ".");

        Put("(");
        if (call.Distinct) Put("DISTINCT ");
        Join(call.Arguments, Expression);
        Put(")");

        if (call.Over is null)
        {
            if (narrow) Put(" AS INTEGER)");
            return;
        }

        Put(" OVER (");
        if (call.Over.PartitionBy.Count > 0)
        {
            Put("PARTITION BY ");
            Join(call.Over.PartitionBy, Expression);
        }
        if (call.Over.OrderBy.Count > 0)
        {
            if (call.Over.PartitionBy.Count > 0) Put(" ");
            Put("ORDER BY ");
            Join(call.Over.OrderBy, Order);
        }
        Put(")");

        if (narrow) Put(" AS INTEGER)");
    }

    /// The functions whose DuckDB equivalent is spelled differently, takes its arguments in another
    /// order, or is not a function at all.
    bool Rewritten(FunctionCall call)
    {
        var name = call.Name[0].Text.ToLowerInvariant();
        var args = call.Arguments;

        switch (name)
        {
            case "getdate" or "sysdatetime":
                Put("current_localtimestamp()");
                return true;

            case "getutcdate" or "sysutcdatetime":
                Put("timezone('UTC', now())");
                return true;

            case "newid":
                Put("uuid()");
                return true;

            // Who is asking is a fixed string here, not a lookup: there is no server-wide principal
            // behind a lake of files, only the session that asked or the account serving it.
            case "suser_sname" or "suser_name" or "user_name" or "original_login":
                Put(SqlText.Literal(context.User));
                return true;

            case "isnull" when args.Count == 2:
                Call("coalesce", args);
                return true;

            // LEN ignores trailing spaces, which is a rule of its own rather than a spelling.
            case "len" when args.Count == 1:
                Put("length(rtrim(");
                Expression(args[0]);
                Put("))");
                return true;

            case "iif" when args.Count == 3:
                Put("CASE WHEN ");
                Expression(args[0]);
                Put(" THEN ");
                Expression(args[1]);
                Put(" ELSE ");
                Expression(args[2]);
                Put(" END");
                return true;

            // CHARINDEX takes the needle first; instr takes the haystack first.
            case "charindex" when args.Count >= 2:
                Call("instr", [args[1], args[0]]);
                return true;

            case "datepart" or "datename" when args.Count == 2:
                Put($"date_part({SqlText.Literal(DatePart(args[0]))}, ");
                Expression(args[1]);
                Put(")");
                return true;

            case "datediff" when args.Count == 3:
                Put($"date_diff({SqlText.Literal(DatePart(args[0]))}, ");
                Expression(args[1]);
                Put(", ");
                Expression(args[2]);
                Put(")");
                return true;

            case "dateadd" when args.Count == 3:
                Put("(");
                Expression(args[2]);
                Put(" + (");
                Expression(args[1]);
                Put($") * INTERVAL '1 {DatePart(args[0])}')");
                return true;

            case "datefromparts" when args.Count == 3:
                Call("make_date", args);
                return true;

            case "datetimefromparts" when args.Count == 7:
                Put("make_timestamp(");
                Join(args.Take(5), Expression);
                Put(", ");
                Seconds(args[5], args[6]);
                Put(")");
                return true;

            case "datetime2fromparts" when args.Count == 8:
                Put("make_timestamp(");
                Join(args.Take(5), Expression);
                Put(", ");
                Seconds(args[5], args[6], args[7]);
                Put(")");
                return true;

            // A `smalldatetime` is minutes and no finer, so the seconds are not an argument at all.
            case "smalldatetimefromparts" when args.Count == 5:
                Put("make_timestamp(");
                Join(args, Expression);
                Put(", 0)");
                return true;

            case "timefromparts" when args.Count == 5:
                Put("make_time(");
                Join(args.Take(2), Expression);
                Put(", ");
                Seconds(args[2], args[3], args[4]);
                Put(")");
                return true;

            // A TIMESTAMPTZ is the instant and not the offset it was written with, which is what
            // `datetimeoffset` maps to everywhere else here -- so the offset is what turns the parts
            // into that instant rather than something carried alongside it. SQL Server requires the
            // two halves of the offset to share a sign, so subtracting both is right for either.
            case "datetimeoffsetfromparts" when args.Count == 10:
                Put("timezone('UTC', make_timestamp(");
                Join(args.Take(5), Expression);
                Put(", ");
                Seconds(args[5], args[6], args[9]);
                Put(") - (");
                Expression(args[7]);
                Put(") * INTERVAL '1 hour' - (");
                Expression(args[8]);
                Put(") * INTERVAL '1 minute')");
                return true;

            case "ceiling" when args.Count == 1:
                Call("ceil", args);
                return true;

            case "square" when args.Count == 1:
                Put("(");
                Expression(args[0]);
                Put(") ^ 2");
                return true;

            // What the store filled in, answered from what it remembers rather than from the files:
            // a row in a layer does not say when it was written, and the last key handed out is the
            // one thing only the process that handed it out knows.
            case "scope_identity" when args.Count == 0:
                Put(Numeric(context.Identity));
                return true;

            case "ident_current" when args.Count == 1:
                Put(Numeric(context.Identities?.Invoke(Named(args[0]))));
                return true;

            // Answered while the statement runs, since the name is most often a parameter.
            case "object_id" when args.Count is 1 or 2:
                Put("duckpg_object_id(");
                Expression(args[0]);
                Put(", ");
                if (args.Count == 2) Expression(args[1]);
                else Put("''");
                Put(")");
                return true;

            default:
                return false;
        }
    }

    /// The …FROMPARTS family passes the fraction of a second apart from the seconds -- in
    /// milliseconds for `datetime`, and in units a trailing precision names for the exact ones --
    /// where DuckDB wants the whole second as one number.
    void Seconds(Expr seconds, Expr fraction, Expr? precision = null)
    {
        Put("(");
        Expression(seconds);
        Put(") + (");
        Expression(fraction);
        Put(") / ");

        if (precision is null)
        {
            Put("1000.0");
            return;
        }

        Put("pow(10.0, ");
        Expression(precision);
        Put(")");
    }

    void Call(string name, List<Expr> arguments)
    {
        Put(name).Put("(");
        Join(arguments, Expression);
        Put(")");
    }

    /// The date part is written as a bare word in T-SQL and as a string everywhere else.
    static string DatePart(Expr expr) => expr switch
    {
        ColumnRef { Parts.Count: 1 } part => Part(part.Parts[0].Text),
        Literal { Kind: LiteralKind.String } literal => Part(literal.Text),
        _ => throw new TSqlException("the date part has to be a name such as day or month", 0),
    };

    static string Part(string part) => part.ToLowerInvariant() switch
    {
        "yy" or "yyyy" => "year",
        "qq" or "q" => "quarter",
        "mm" or "m" => "month",
        "dy" or "y" => "dayofyear",
        "dd" or "d" => "day",
        "wk" or "ww" => "week",
        "dw" or "w" => "dayofweek",
        "hh" => "hour",
        "mi" or "n" => "minute",
        "ss" or "s" => "second",
        "ms" => "millisecond",
        "mcs" => "microsecond",
        "ns" => "nanosecond",
        var other => other,
    };

    // ---- names and types -------------------------------------------------------------------------

    /// Everything is quoted on the way out: DuckDB matches quoted identifiers without case anyway,
    /// so quoting costs nothing and keeps a column called `order` from becoming a keyword.
    static string Quote(Name name) => SqlText.Quote(name.Text);

    string TypeName(TypeRef type)
    {
        var arguments = type.Arguments.Count > 0 && !type.Arguments[0].Equals("max", StringComparison.OrdinalIgnoreCase)
            ? $"({string.Join(", ", type.Arguments)})"
            : "";

        return type.Name.ToLowerInvariant() switch
        {
            "bit" => "BOOLEAN",
            "tinyint" => "UTINYINT",
            "smallint" => "SMALLINT",
            "int" or "integer" => "INTEGER",
            "bigint" => "BIGINT",
            "real" => "FLOAT",
            "float" or "double precision" => "DOUBLE",
            "money" => "DECIMAL(19,4)",
            "smallmoney" => "DECIMAL(10,4)",
            "decimal" or "numeric" => $"DECIMAL{(arguments.Length > 0 ? arguments : "(18,0)")}",
            "date" => "DATE",
            "time" => "TIME",
            "datetime" or "datetime2" or "smalldatetime" => "TIMESTAMP",
            "datetimeoffset" => "TIMESTAMPTZ",
            "uniqueidentifier" => "UUID",
            "binary" or "varbinary" or "image" => "BLOB",
            "char" or "nchar" or "varchar" or "nvarchar" or "text" or "ntext" or "xml" or "sql_variant"
                or "character" or "character varying" => "VARCHAR",
            // Not a SQL Server type, so it is one the caller means literally -- DuckDB has many.
            _ => type.Name.ToUpperInvariant() + arguments,
        };
    }
}
