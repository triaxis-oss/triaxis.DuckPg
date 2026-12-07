using System.IO.Compression;
using System.Xml.Linq;

namespace triaxis.DuckPg.Tests;

/// A dacpac is a zip holding a model.xml, so a test can write one without DacFx anywhere near it.
static class Dacpac
{
    static readonly XNamespace Dac = "http://schemas.microsoft.com/sqlserver/dac/Serialization/2012/02";

    public record TableModel(string Name, (string Column, string Type)[] Columns, string[] Key,
                            (string Column, string Expression)[]? Defaults = null,
                            string[]? Identity = null,
                            (string Name, string[] Columns, bool AsIndex)[]? Uniques = null,
                            (string Name, string[] Columns, string Filter)[]? Filtered = null,
                            (string Name, string Expression)[]? Checks = null,
                            string[]? NotNull = null);

    /// A view is modelled as its query alone -- the `CREATE VIEW` header never reaches model.xml.
    public record ViewModel(string Name, string Query);

    /// A scalar function: its parameters in order, what it returns, and the body DacFx keeps --
    /// the `BEGIN … END` alone, since the header never reaches model.xml either.
    public record FunctionModel(string Name, string[] Parameters, string ReturnType, string Body);

    /// What one table's columns say about another's, as DacFx writes a foreign key.
    public record ReferenceModel(string Name, string Table, string[] Columns, string Parent, string[] ParentColumns,
                                 string OnDelete = "NoAction");

    public static void Write(string path, params TableModel[] tables) => Write(path, tables, []);

    public static void Write(string path, TableModel[] tables, params ViewModel[] views) =>
        Write(path, tables, views, []);

    public static void Write(string path, TableModel[] tables, ViewModel[] views, ReferenceModel[] references,
                             FunctionModel[]? functions = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var model = new XElement(Dac + "DataSchemaModel",
            new XElement(Dac + "Model",
                tables.Select(Element)
                      .Concat(tables.Where(t => t.Key.Length > 0).Select(Key))
                      .Concat(tables.SelectMany(Uniques))
                      .Concat(tables.SelectMany(Filtered))
                      .Concat(tables.SelectMany(Checks))
                      .Concat(tables.SelectMany(Defaults))
                      .Concat(views.Select(View))
                      .Concat(references.Select(Reference))
                      .Concat((functions ?? []).Select(Function))));

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var entry = archive.CreateEntry("model.xml").Open();
        new XDocument(model).Save(entry);
    }

    static XElement Element(TableModel table) =>
        El("SqlTable", $"[dbo].[{table.Name}]",
            Rel("Columns", [.. table.Columns.Select(c =>
                El("SqlSimpleColumn", $"[dbo].[{table.Name}].[{c.Column}]",
                    Properties(table, c.Column),
                    Rel("TypeSpecifier", El("SqlTypeSpecifier", null, Rel("Type", Ref($"[{c.Type}]"))))))]));

    /// A store-generated column and one that allows no nulls each say so with a property of their
    /// own, as DacFx writes them.
    static IEnumerable<XElement> Properties(TableModel table, string column)
    {
        if (table.Identity?.Contains(column) == true) yield return Property("IsIdentity", "True");
        if (table.NotNull?.Contains(column) == true) yield return Property("IsNullable", "False");
    }

    static XElement Property(string name, string value) =>
        new(Dac + "Property", new XAttribute("Name", name), new XAttribute("Value", value));

    static XElement View(ViewModel view) =>
        El("SqlView", $"[dbo].[{view.Name}]", Script("QueryScript", view.Query));

    /// The return type sits under the function's own `Type`, each parameter under `Parameters`
    /// with its name qualified by the function's, and the body is a script one relationship down.
    static XElement Function(FunctionModel function) =>
        El("SqlScalarFunction", $"[dbo].[{function.Name}]",
            Rel("Type", El("SqlTypeSpecifier", null, Rel("Type", Ref($"[{function.ReturnType}]")))),
            Rel("Parameters", [.. function.Parameters.Select(p =>
                El("SqlSubroutineParameter", $"[dbo].[{function.Name}].[@{p}]"))]),
            Rel("FunctionBody", El("SqlScriptFunctionImplementation", null, Script("BodyScript", function.Body))));

    /// A default is its own element, pointing back at the column it belongs to.
    static IEnumerable<XElement> Defaults(TableModel table) =>
        (table.Defaults ?? []).Select(d =>
            El("SqlDefaultConstraint", $"[dbo].[DF_{table.Name}_{d.Column}]",
                Script("DefaultExpressionScript", d.Expression),
                Rel("DefiningTable", Ref($"[dbo].[{table.Name}]")),
                Rel("ForColumn", Ref($"[dbo].[{table.Name}].[{d.Column}]"))));

    /// DacFx writes a script as a nested `Value`, in CDATA -- not as a property attribute.
    static XElement Script(string name, string sql) =>
        new(Dac + "Property", new XAttribute("Name", name), new XElement(Dac + "Value", new XCData(sql)));

    /// A foreign key names the table it defines on, the columns it is over, and the table and
    /// columns it points at.
    /// DacFx numbers the delete action and omits the property when it is the default, so a model a
    /// test writes has to do the same -- a helper that spelled it out would test nothing.
    static readonly string[] DeleteActions = ["NoAction", "Cascade", "SetNull", "SetDefault"];

    static XElement Reference(ReferenceModel reference) =>
        El("SqlForeignKeyConstraint", $"[dbo].[{reference.Name}]",
            Array.IndexOf(DeleteActions, reference.OnDelete) is var action and > 0
                ? [new XElement(Dac + "Property", new XAttribute("Name", "OnDeleteAction"),
                                new XAttribute("Value", action.ToString()))]
                : (object[])[],
            Rel("DefiningTable", Ref($"[dbo].[{reference.Table}]")),
            Rel("ForeignTable", Ref($"[dbo].[{reference.Parent}]")),
            Rel("Columns", [.. reference.Columns.Select(c => Ref($"[dbo].[{reference.Table}].[{c}]"))]),
            Rel("ForeignColumns", [.. reference.ParentColumns.Select(c => Ref($"[dbo].[{reference.Parent}].[{c}]"))]));

    static XElement Key(TableModel table) =>
        El("SqlPrimaryKeyConstraint", $"[dbo].[PK_{table.Name}]",
            Rel("DefiningTable", Ref($"[dbo].[{table.Name}]")),
            Over(table, table.Key));

    /// A `UNIQUE` constraint and a unique index say the same thing and are written differently: the
    /// constraint names its table through a relationship, the index carries it in its own name and
    /// says it is unique with a property DacFx leaves out altogether when it is not.
    static IEnumerable<XElement> Uniques(TableModel table) =>
        (table.Uniques ?? []).Select(u => u.AsIndex
            ? El("SqlIndex", $"[dbo].[{table.Name}].[{u.Name}]",
                new XElement(Dac + "Property", new XAttribute("Name", "IsUnique"), new XAttribute("Value", "True")),
                Over(table, u.Columns),
                Rel("IndexedObject", Ref($"[dbo].[{table.Name}]")))
            : El("SqlUniqueConstraint", $"[dbo].[{u.Name}]",
                Over(table, u.Columns),
                Rel("DefiningTable", Ref($"[dbo].[{table.Name}]"))));

    /// A filtered unique index, which is a unique index carrying the predicate it is a rule over --
    /// written as a script the way every other T-SQL in the model is.
    static IEnumerable<XElement> Filtered(TableModel table) =>
        (table.Filtered ?? []).Select(f =>
            El("SqlIndex", $"[dbo].[{table.Name}].[{f.Name}]",
                new XElement(Dac + "Property", new XAttribute("Name", "IsUnique"), new XAttribute("Value", "True")),
                Script("FilterPredicate", f.Filter),
                Over(table, f.Columns),
                Rel("IndexedObject", Ref($"[dbo].[{table.Name}]"))));

    /// A `CHECK` is its own element carrying the predicate as a script, pointing back at the table
    /// whose rows it is about.
    static IEnumerable<XElement> Checks(TableModel table) =>
        (table.Checks ?? []).Select(c =>
            El("SqlCheckConstraint", $"[dbo].[{c.Name}]",
                Script("CheckExpressionScript", c.Expression),
                Rel("DefiningTable", Ref($"[dbo].[{table.Name}]"))));

    /// The columns a key, a constraint or an index is over, as the specifications all three share.
    static XElement Over(TableModel table, string[] columns) =>
        Rel("ColumnSpecifications", [.. columns.Select(c =>
            El("SqlIndexedColumnSpecification", null, Rel("Column", Ref($"[dbo].[{table.Name}].[{c}]"))))]);

    /// Everything in this format is an Element reached through a named Relationship, one Entry deep.
    static XElement El(string type, string? name, params object[] content) =>
        new(Dac + "Element", new XAttribute("Type", type),
            name is null ? null : new XAttribute("Name", name), content);

    static XElement Rel(string name, params XElement[] entries) =>
        new(Dac + "Relationship", new XAttribute("Name", name),
            entries.Select(e => new XElement(Dac + "Entry", e)));

    static XElement Ref(string name) => new(Dac + "References", new XAttribute("Name", name));
}
