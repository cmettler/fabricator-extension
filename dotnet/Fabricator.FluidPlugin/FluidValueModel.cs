// Copyright (c) Christoph Mettler and contributors.
// SPDX-License-Identifier: Apache-2.0
// See LICENSE in the project root for license information.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Fabricator.Bridge;
using Fluid;
using Fluid.Values;

namespace Fabricator.FluidPlugin;

/// <summary>
/// The ONE value model shared by every function this plugin ships: how a params bag — a DuckDB STRUCT/MAP, or
/// a JSON string — becomes template variables, and how a value renders, compares and arithmetics inside a
/// template.
///
/// <para>It is deliberately one type rather than one per function. <c>fluid_render</c> produces TEXT and
/// <c>fluid_replacement_query</c> produces SQL, but a params bag means the same thing in both, and two mappings that
/// drifted would make the same JSON render differently depending on which function you called.</para>
///
/// <para><b>⚠⚠ THE MEASUREMENT THIS FILE EXISTS FOR — Fluid 3.0.0-beta.7 understands
/// <c>System.Text.Json</c>'s <see cref="JsonNode"/> natively, and that support RENDERS CORRECTLY WHILE
/// COMPUTING WRONG.</b> Bound with no converter, every one of <c>{{ d.i }}</c>, <c>{{ d.big }}</c>,
/// <c>{{ d.o.a.b }}</c>, <c>{% for x in d.arr %}</c>, <c>d.arr[1]</c>, <c>d.arr.size</c> is exactly right —
/// and <c>{% if d.i &gt; 1 %}</c> with <c>i = 3</c> takes the ELSE branch, <c>{{ d.money | plus: 1 }}</c>
/// with 19.99 renders <c>1</c>, <c>{% if d.s == 'x' %}</c> with <c>s = "x"</c> is FALSE, and summing an array
/// in a loop yields 0. The leaves arrive as opaque nodes, so they format faithfully and compare as nothing.
/// <b>A render-only test suite passes 100% against that.</b> For <c>fluid_replacement_query</c>, where the rendered text
/// IS the SQL, a wrong <c>{% if %}</c> branch is a wrong statement — so the converter below is load-bearing
/// rather than an optimisation, and <c>verify_plugin_fluid</c> asserts COMPARISON and ARITHMETIC precisely
/// because rendering cannot tell the two builds apart.</para>
/// </summary>
internal static class FluidValueModel
{
    /// <summary>
    /// Shared options: the JSON leaf converter plus the SQL-quoting filters. Fluid documents
    /// <c>TemplateOptions</c> as reusable across contexts, and this instance is never mutated after
    /// construction.
    /// </summary>
    internal static readonly TemplateOptions Options = Build();

    /// <summary>The variable the WHOLE params bag is bound under, whatever its shape.</summary>
    internal const string BagVariable = "params";

    /// <summary>A fresh context over the shared <see cref="Options"/>.</summary>
    internal static TemplateContext NewContext() => new(Options);

    private static TemplateOptions Build()
    {
        // Fluid 3.0.0-beta.9: options are immutable and built once with a TemplateOptionsBuilder.
        var o = new TemplateOptionsBuilder();

        // Leaves ONLY: returning null means "not handled", so JsonObject/JsonArray keep Fluid's own native
        // handling — member access, iteration, .size, indexing, all MEASURED correct without us.
        o.AddValueConverter(v => v is JsonValue jv ? JsonLeaf(jv) : null);

        // Rendered text becomes SQL in fluid_replacement_query, so give the author an explicit way to say "quote this".
        // NOT automatic: a template must be able to emit raw SQL fragments — that is the entire point of a
        // SQL-generating function — so quoting is opt-in per interpolation and loudly documented.
        o.AddFilter("sql", (input, _, ctx) =>
            new ValueTask<FluidValue>(StringValue.Create(SqlLiteral(input, ctx), encode: false)));
        // ⚠ `query` is registered ONCE, HERE, rather than per context: this TemplateOptions is a static
        // singleton, so a per-render AddFilter would mutate shared state on every call. The function form
        // of the same name is per-context (FluidEngine); the caller travels in AmbientValues.
        o.AddFilter(FluidHostQuery.FunctionName, FluidHostQuery.Filter);
        // ⚠ The write-side twin, registered unconditionally on the SHARED options like query's. It is
        // available on BOTH surfaces; in fluid_replacement_query that means it writes during BINDING, which repeats —
        // see FluidHostExec.
        o.AddFilter(FluidHostExec.FunctionName, FluidHostExec.Filter);
        o.AddFilter("sql_ident", (input, _, ctx) =>
            new ValueTask<FluidValue>(StringValue.Create(DuckSql.QuoteIdent(input.ToStringValue(ctx)), encode: false)));
        // The inverse, for a name that arrives ALREADY quoted — `{{ n | unquote_ident | sql_ident }}` is how
        // a template normalises a caller-supplied identifier. ⚠ It declines the ambiguous shapes rather than
        // guessing (`"a"."b"` is two identifiers, not one); see DuckSql.UnquoteIdent.
        o.AddFilter("unquote_ident", (input, _, ctx) =>
            new ValueTask<FluidValue>(
                StringValue.Create(DuckSql.UnquoteIdent(input.ToStringValue(ctx)), encode: false)));

        // {% include %} / {% render %} resolve through DuckDB's FileSystem against fluid_template_root.
        // ⚠ ONE instance on the shared static, and safe here where a per-render FILTER would not be: Fluid
        // passes the TemplateContext to the provider, so the root, the read cache and the failure record all
        // travel per call rather than on this object. See HostTemplateFileProvider.
        o.WithFileProvider(new HostTemplateFileProvider());

        return o.Build();
    }

    /// <summary>Binds the params bag as the single template variable <see cref="BagVariable"/>.</summary>
    /// <param name="ctx">The context to populate.</param>
    /// <param name="paramsCol">The ANY-declared argument column: a STRUCT, a MAP, a JSON string, a LIST, a
    /// scalar, or all-null.</param>
    /// <param name="row">Which row of that column supplies this call's variables.</param>
    internal static void Bind(TemplateContext ctx, IArrowArray? paramsCol, int row)
    {
        SetVariable(ctx, BagVariable, CaptureBag(paramsCol, row));
        // ⚠ The SAME bag on the SQL side, as `getvariable('params')`. The factory closes over the LIVE
        // column, which is safe on the two surfaces reaching here and ONLY on them: fluid_render and
        // fluid_replacement_query both render INSIDE the call that owns these arguments, so the connection — and hence
        // the copy — can only be opened while they are still alive. The three deferred surfaces bind their
        // own, already-copied, batch instead.
        FluidRenderSession.For(ctx)?.BindVariable(BagVariable, () => CopyBagRow(paramsCol, row));
    }

    /// <summary>
    /// The params bag as a PLAIN VALUE, so a caller can bind it to a context LATER — after the Arrow batch
    /// it came from is gone.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠⚠ <b>ONE VARIABLE, <see cref="BagVariable"/>, AND NOTHING ELSE.</b> A bag's members used to ALSO be
    /// spread as top-level variables, so <c>params := {'n': 7}</c> bound both <c>{{ n }}</c> and
    /// <c>{{ params.n }}</c>. The spread is GONE (user decision) and there is no alias: <c>{{ n }}</c> now
    /// renders empty. One spelling means a member can no longer shadow, or be shadowed by, anything else in
    /// the template's namespace — an ambient like <c>is_bind</c>, an <c>{% assign %}</c>, or a variable a
    /// future version introduces. It also removes the question of which of two spellings a reader is
    /// looking at.
    /// </para>
    /// <para>
    /// ⚠⚠ <b>Safe to outlive the batch because <see cref="ReadCell"/> is EAGER ALL THE WAY DOWN</b>, which
    /// was checked rather than assumed: a STRUCT materialises through <c>EagerStruct</c>, a MAP through
    /// <see cref="ArrowMap"/> (whose constructor copies every entry), a LIST through <c>ReadList</c>, and
    /// every scalar is a .NET value. Nothing returned here holds an <c>IArrowArray</c>. Were any leaf lazy
    /// it would read a disposed batch's nulled buffers at render time — the exact NullReferenceException
    /// the eagerness note on the STRUCT case records.
    /// </para>
    /// <para>
    /// That matters most for <c>fluid_query_batch</c>, whose bind args are gone by the time its groups
    /// render, and whose context must be per-EXECUTION (a binding is reused across prepared re-executions,
    /// so a context built at bind would carry one execution's state into the next).
    /// </para>
    /// </remarks>
    internal static object? CaptureBag(IArrowArray? paramsCol, int row)
    {
        if (paramsCol is null or NullArray || row >= paramsCol.Length || paramsCol.IsNull(row))
        {
            // ⚠ NULL, which SetVariable maps to Liquid's nil — so `{% if params %}` is how a template asks
            // whether a bag was passed at all, and every `{{ params.x }}` in it renders empty rather than
            // failing.
            return null;
        }
        return paramsCol switch
        {
            // ⚠ A JSON string bag is PARSED, not returned as text: a VARCHAR bag IS JSON. Any root is
            // accepted — object, array or scalar — because the bag no longer has to have members.
            StringArray json => ParseParamsJson(json.GetString(row)),
            // ⚠ Everything else goes through ReadCell, which handles STRUCT, MAP, LIST and every scalar,
            // and THROWS on a type it does not know, naming the fix. A LIST or a scalar used to match no
            // case at all and bind nothing SILENTLY.
            _ => ReadCell(paramsCol, row),
        };
    }

    /// <summary>
    /// The params bag as a ONE-ROW Arrow batch whose single column is named <see cref="BagVariable"/> —
    /// the form <see cref="FluidRenderSession.BindVariable"/> stages back into DuckDB, so the same bag a
    /// template reads as <c>{{ params.x }}</c> is also readable from its SQL as
    /// <c>getvariable('params').x</c>. <see langword="null"/> when no bag was passed, which leaves the
    /// variable UNSET — and an unset variable already reads as NULL, so nothing is lost by not writing one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠⚠ <b>DEEP-COPIED, via an IPC round trip, and both halves of that are load-bearing.</b> The bag
    /// arrives as one cell of a BORROWED args batch, so the deferred surfaces — whose execution session is
    /// created long after their bind arguments are freed — would otherwise stage released memory. And the
    /// round trip NORMALISES the slice: a sliced Arrow array carries an offset its children do not, whereas
    /// an IPC message is self-contained by construction, so what DuckDB imports cannot depend on how
    /// Apache.Arrow happens to represent a view. A bag is a handful of scalars, so the copy is noise.
    /// </para>
    /// <para>
    /// ⚠ The sliced view is deliberately NOT disposed: its buffers are the CALLER'S, shared with the batch
    /// it was cut from, and disposing a view of an imported array is the double-release that surfaces as an
    /// access violation inside Apache.Arrow's own release callback. Only the returned COPY is ours.
    /// </para>
    /// </remarks>
    internal static RecordBatch? CopyBagRow(IArrowArray? paramsCol, int row)
    {
        if (paramsCol is null or NullArray || row >= paramsCol.Length || paramsCol.IsNull(row))
        {
            return null;
        }
        var schema = new Schema(new[] { new Field(BagVariable, paramsCol.Data.DataType, nullable: true) },
                                null);
        var view = new RecordBatch(schema,
                                   new[] { ArrowArrayFactory.BuildArray(paramsCol.Data.Slice(row, 1)) }, 1);
        var ms = new MemoryStream();
        using (var w = new ArrowStreamWriter(ms, schema, leaveOpen: true))
        {
            w.WriteRecordBatch(view);
            w.WriteEnd();
        }
        ms.Position = 0;
        using var r = new ArrowStreamReader(ms);
        return r.ReadNextRecordBatch();
    }

    /// <summary>
    /// One column of a bind-time args batch, BY NAME.
    /// </summary>
    /// <remarks>
    /// ⚠ By name, never by position: a NAMED parameter is present only when SUPPLIED, so its column index
    /// depends on the call site — and a CONSTANT one is present only when the host could recover its value.
    /// Shared by every Fluid function that reads bind arguments so the rule cannot exist in two versions.
    /// </remarks>
    internal static IArrowArray? ArgColumn(RecordBatch? args, string name)
    {
        if (args is null)
        {
            return null;
        }
        int i = args.Schema.GetFieldIndex(name);
        return i >= 0 ? args.Column(i) : null;
    }

    /// <summary>
    /// A VARCHAR params bag: parsed as JSON when it is JSON, and taken as a plain string when it is not.
    /// ANY JSON root is accepted — object, array or scalar.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⚠ It used to REFUSE anything but an object, because members were the only thing a bag could
    /// contribute. With the bag itself bound under <see cref="BagVariable"/> that refusal would reject a
    /// perfectly usable value: `'[1,2]'` is `params[0]`, `params.size`, `{% for x in params %}`.
    /// </para>
    /// <para>
    /// ⚠⚠ <b>AND IT USED TO REFUSE A PLAIN STRING, which was a real inconsistency</b> (user, 2026-09-13):
    /// every other scalar bag works — <c>5</c>, <c>current_timestamp</c>, a BLOB — while VARCHAR alone was
    /// reinterpreted, so <c>fluid_render(t, 'result')</c> failed with a JSON parse error. The type cannot
    /// settle it: DuckDB only exports its JSON type as <c>arrow.json</c> when
    /// <c>arrow_lossless_conversion</c> is on (<c>arrow_converter.cpp</c>: <i>"we only export it as json if
    /// arrow_lossless_conversion = True"</i>), and this boundary forces that OFF for an unrelated,
    /// load-bearing reason — with it on, DuckDB exports BOOLEAN as Int8 and the SQL Server mapper emits
    /// SMALLINT instead of BIT. MEASURED: a <c>::JSON</c> bag reaches here indistinguishable from VARCHAR.
    /// </para>
    /// <para>
    /// ⚠⚠ <b>SO THE CONTENT DECIDES — BUT A PARSE FAILURE IS STILL AN ERROR WHERE THE CALLER PLAINLY MEANT
    /// JSON.</b> Text beginning <c>{</c> or <c>[</c> is an object or array attempt, and the commonest bag
    /// mistake is a malformed one (a missing brace); binding <c>'{"x": 5'</c> as a STRING would leave every
    /// <c>{{ params.x }}</c> rendering empty with nothing failing. Everything else is JSON if it parses —
    /// which keeps <c>'5'</c>, <c>'true'</c> and <c>'"result"'</c> meaning exactly what they did — and a
    /// plain string otherwise.
    /// </para>
    /// </remarks>
    private static object? ParseParamsJson(string json)
    {
        bool looksStructured = false;
        foreach (var c in json)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }
            looksStructured = c == '{' || c == '[';
            break;
        }
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            if (looksStructured)
            {
                throw new ArgumentException(
                    $"fabricator: params starts with '{(looksStructured ? json.TrimStart()[0] : ' ')}' so it "
                    + $"is read as JSON, and it is not valid JSON: {ex.Message}", ex);
            }
            // ⚠ NOT an error: a bag that is not trying to be an object or an array is just a value, and a
            // VARCHAR value is a string. `{% if params %}` and `{{ params }}` then work as for any scalar.
            return json;
        }
    }

    /// <summary>Binds one template variable, mapping a missing value to Liquid's <c>nil</c>.</summary>
    /// <remarks>
    /// ⚠ A NULL is ordinary here, not an edge case: a STRUCT field can be NULL and JSON has <c>null</c>.
    /// <para>Fluid v3 annotates <c>SetValue(string, object)</c> as taking a NON-NULLABLE object, while its
    /// body maps null to <see cref="NilValue.Instance"/> anyway — so passing null would work and would warn.
    /// Routing null to the <c>FluidValue</c> overload OURSELVES keeps us off that implementation detail,
    /// which matters more than usual because the Fluid pin is a PRERELEASE: an internal null-handling branch
    /// is exactly the kind of thing that moves between betas, and it would move SILENTLY.</para>
    /// </remarks>
    /// <summary>The rows of a LIVE batch as a Fluid array — wrappers over the Arrow, with no cell copied.</summary>
    /// <remarks>
    /// <para>
    /// ⚠⚠ <b><see cref="ArrowStruct"/>, not <c>EagerStruct</c>, and the difference is the whole point.</b>
    /// The eager one exists because <c>FluidHostQuery.ReadRows</c> disposes each batch as it consumes it, so
    /// a row there cannot hold the arrays and every cell must be copied into a <c>FluidValue</c>. Where the
    /// batch is ALIVE for the render — a per-chunk surface's own input — a row can be three references and
    /// an int, reading its members from the Arrow on access.
    /// </para>
    /// <para>
    /// ⚠ <b>The caller owes the batch's lifetime.</b> The rows read from it whenever the template touches
    /// them, so it must outlive the render. Disposing it first is a NullReferenceException on the first cell
    /// (Apache.Arrow nulls a disposed batch's arrays) — loud and deterministic, not the silent native class.
    /// </para>
    /// <para>
    /// ⚠ The rows are made ON FIRST READ (<see cref="ArrowRowList"/>, Fluid #1057): Fluid's
    /// <see cref="ArrayValue"/> reads its items by index (<c>IFluidArray</c>), so <c>for … limit:</c>,
    /// <c>offset</c>, <c>first</c>, <c>last</c>, <c>[i]</c>, <c>size</c> and <c>slice</c> touch only the rows they
    /// need, while output, equality and <c>contains</c> keep Fluid's own semantics.
    /// </para>
    /// </remarks>
    internal static FluidValue RowsOver(RecordBatch batch) => RowsOver(new[] { batch });

    /// <summary><see cref="RowsOver(RecordBatch)"/> over several batches, in order: a query's result, whose
    /// <paramref name="lease"/> says when the batches are gone.</summary>
    internal static FluidValue RowsOver(IReadOnlyList<RecordBatch> batches, RowLease? lease = null) =>
        ArrayValue.Create(new ArrowRowList(batches, lease));

    internal static void SetVariable(TemplateContext ctx, string name, object? value)
    {
        if (value is null)
        {
            ctx.SetValue(name, NilValue.Instance);
        }
        else if (value is FluidValue already)
        {
            // ⚠ The FluidValue overload EXPLICITLY. The MAP path yields values that are already
            // FluidValues, and routing one through the object overload would hand it to FluidValue.Create
            // to be wrapped a second time. It reached ctx.SetValue directly before this method took over
            // that path, and this keeps it doing so.
            ctx.SetValue(name, already);
        }
        else
        {
            ctx.SetValue(name, value);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // JSON leaves
    // ------------------------------------------------------------------------------------------------

    /// <summary>One JSON leaf as a CLR value Fluid can compute with.</summary>
    /// <remarks>
    /// <b>⚠ BOTH ARMS ARE REAL and each has its own caller — MEASURED, not assumed.</b>
    /// <c>GetValue&lt;object&gt;()</c> hands back a <see cref="JsonElement"/> for a node PARSED FROM TEXT
    /// (every call through this plugin today) and an already-boxed CLR value for a node BUILT IN MEMORY
    /// (<c>String</c>/<c>Int32</c>/<c>Double</c>/<c>Boolean</c>), which is the shape a future in-process
    /// caller — a Fluid <c>query</c> function assembling a model, say — would produce.
    /// </remarks>
    internal static object? JsonLeaf(JsonValue jv)
    {
        var raw = jv.GetValue<object>();
        if (raw is not JsonElement e)
        {
            return raw is double d ? Number(d, jv.GetPath()) : raw;
        }
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                return e.GetString();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            case JsonValueKind.Null:
                return null;
            case JsonValueKind.Number:
                // ⚠⚠ THE LADDER, and every rung was measured. int64 FIRST because it is exact for every
                // integer a JSON document can hold in one: 9007199254740993 renders exactly here and comes
                // back 9007199254740990 through a double, since Fluid's decimal conversion keeps only 15
                // significant digits. decimal SECOND because it is exact for ordinary fractional values, and
                // it is what makes `19.99` stay `19.99`. double LAST, and only to reach Number()'s refusal —
                // a magnitude decimal cannot hold is one Fluid cannot represent at all.
                if (e.TryGetInt64(out var l))
                {
                    return l;
                }
                if (e.TryGetDecimal(out var m))
                {
                    // ⚠ decimal's RANGE is not its RESOLUTION: 1e-30 converts happily, and converts to ZERO.
                    return m == 0m && !IsJsonZero(e) ? Unrepresentable(e.GetRawText(), jv.GetPath()) : m;
                }
                return Number(e.GetDouble(), jv.GetPath());
            default:
                return null;
        }
    }

    private static bool IsJsonZero(JsonElement e) => e.TryGetDouble(out var d) && d == 0d;

    /// <summary>A DECIMAL as Fluid's number (a System.Decimal), refused when it has no exact one.</summary>
    /// <remarks>⚠ Not <c>GetValue</c> alone: Arrow's conversion CUTS a fraction System.Decimal cannot hold (a
    /// DECIMAL(38,18) value lost its last nine digits), which here is a wrong number spliced into a statement.
    /// A precision of 28 or less always fits.</remarks>
    private static object Decimal(Decimal128Array a, int index)
    {
        if (((Decimal128Type)a.Data.DataType).Precision <= 28)
        {
            return a.GetValue(index)!.Value;
        }
        var s = a.GetSqlDecimal(index)!.Value;
        if (s.Scale > 28)
        {
            var cut = System.Data.SqlTypes.SqlDecimal.AdjustScale(s, 28 - s.Scale, fRound: false);
            if ((cut == s).IsTrue)
            {
                s = cut; // only trailing zeros were dropped
            }
        }
        return s.Scale <= 28 && s.Data[3] == 0 ? s.Value : Unrepresentable(s.ToString(), "a DECIMAL value");
    }

    /// <summary>
    /// A CLR double on its way into a template, refused when Fluid's DECIMAL number model cannot hold it.
    /// </summary>
    /// <remarks>
    /// ⚠ Without this the failure is Fluid's own <c>OverflowException("Value was either too large or too
    /// small for a Decimal")</c> — raised mid-render, naming neither the parameter nor the value — or, worse,
    /// a SILENT zero. In <c>fluid_replacement_query</c> a silent zero is a wrong number spliced into a SQL statement, so
    /// refusing is the only safe direction.
    /// </remarks>
    private static object Number(double d, string where)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
        {
            return Unrepresentable(Render(d), where);
        }
        try
        {
            var m = Convert.ToDecimal(d); // exactly what Fluid does when it builds a NumberValue
            if (m == 0m && d != 0d)
            {
                return Unrepresentable(Render(d), where);
            }
            return m;
        }
        catch (OverflowException)
        {
            return Unrepresentable(Render(d), where);
        }
    }

    private static string Render(double d) =>
        d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    private static object Unrepresentable(string rendered, string where) =>
        throw new ArgumentException(
            $"fabricator: the number {rendered} at '{where}' cannot be represented in a template — Fluid's "
            + "number model is DECIMAL (about ±7.9e28, with no resolution below ~1e-28), so this value would "
            + "otherwise render as 0 or fail mid-render. Pass it as a string if you only need to print it.");

    // ------------------------------------------------------------------------------------------------
    // Arrow cells
    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// One Arrow value as something a template can render, compare and iterate — the SAME unboxing a query
    /// result row will need, which is why it lives here rather than inside the render function.
    /// </summary>
    /// <remarks>
    /// <b>⚠ A deliberate superset of <c>ArrowValueReader.ReadScalar</c>, not an accidental duplicate.</b>
    /// That type lives in <c>Fabricator.Bridge</c>, and a plugin references only
    /// <c>Fabricator.Abstractions</c> — the minimal, stable surface out-of-tree plugins are written against
    /// (<c>IScalarFunction</c>'s own doc says <c>ArrowValueReader</c> is available only "if a provider
    /// references the bridge"). Widening this plugin's reference to save the flat cases would make the
    /// in-tree example stop demonstrating the surface third-party authors actually have — and the NESTED
    /// cases have no counterpart there at all, because the bridge's reader exists for FILTER values, which
    /// are scalars by construction.
    /// </remarks>
    internal static object? ReadCell(IArrowArray array, int index)
    {
        if (array.IsNull(index))
        {
            return null;
        }
        switch (array)
        {
            case BooleanArray a: return a.GetValue(index);
            case Int8Array a: return a.GetValue(index);
            case Int16Array a: return a.GetValue(index);
            case Int32Array a: return a.GetValue(index);
            case Int64Array a: return a.GetValue(index);
            case UInt8Array a: return a.GetValue(index);
            case UInt16Array a: return a.GetValue(index);
            case UInt32Array a: return a.GetValue(index);
            case UInt64Array a: return a.GetValue(index);
            case FloatArray a: return Number(a.GetValue(index)!.Value, "a REAL value");
            case DoubleArray a: return Number(a.GetValue(index)!.Value, "a DOUBLE value");
            case Decimal128Array a: return Decimal(a, index);
            case Decimal256Array a: return a.GetValue(index);
            case StringArray a: return a.GetString(index);
            case LargeStringArray a: return a.GetString(index);
            case BinaryArray a: return Convert.ToHexString(a.GetBytes(index)).ToLowerInvariant();
            case Date32Array a: return AsUtc(a.GetDateTime(index));
            case Date64Array a: return AsUtc(a.GetDateTime(index));
            // /!\ NOT a local copy: the shared decision from Fabricator.Common, which the Bridge's own
            // filter marshaling uses too. See the note where the local duplicate used to be.
            // ⚠ A TIMESTAMPTZ arrives as a DateTimeOffset and is handed to Fluid as its UTC instant (a DateTime of
            // Kind Utc): since Fluid 3.0 a date renders like Ruby's Time#to_s, '2026-09-01 12:34:56 +0000' for an
            // offset and '2026-09-01 12:34:56 UTC' for a Utc DateTime, and DuckDB reads only the second as a
            // TIMESTAMPTZ ("Unknown TimeZone '+0000'", measured). The instant is the same; `| sql` and `| date:`
            // see the same DateTimeOffset either way (Fluid's date model is one DateTimeOffset).
            case TimestampArray a:
            {
                var ts = ArrowValueReader.ReadTimestamp(a, index);
                return ts is DateTimeOffset o ? o.UtcDateTime : ts;
            }
            // ⚠⚠ EAGER, not `new ArrowStruct(s, index)`. A lazy wrapper here reads its members at RENDER
            // time, and on a QUERY RESULT the RecordBatch is long disposed by then — Apache.Arrow nulls a
            // disposed batch's buffers, so `{{ r[0].s.a }}` died with a NullReferenceException out of
            // SharedMemoryHandle.get_Memory(). The eagerness `EagerStruct` gives a ROW has to reach all the
            // way down, or it only holds for the first level.
            case StructArray s:
                return DictionaryValue.Create(
                    new EagerStruct(((StructType)s.Data.DataType).Fields, s.Fields, index));
            // ⚠ MapArray BEFORE ListArray, and the compiler is what caught it: Apache.Arrow declares
            // `MapArray : ListArray`, so the list case matches a MAP first. Ordered the other way this is
            // not an error but a silently WRONG SHAPE - a MAP would arrive as a list of key/value structs,
            // which renders and iterates happily while every lookup by key fails.
            case MapArray m: return MapValue(m, index);
            case ListArray l: return ReadList(l.GetSlicedValues(index));
            case LargeListArray l: return ReadList(l.GetSlicedValues(index));
            case FixedSizeListArray l: return ReadList(l.GetSlicedValues(index));
            default:
                throw new NotSupportedException(
                    $"fabricator: unsupported params field type {array.Data.DataType.TypeId} — pass the "
                    + "params as a JSON string, or cast the field to a supported type.");
        }
    }

    private static object ReadList(IArrowArray? values)
    {
        var items = new List<object?>();
        if (values is not null)
        {
            for (int i = 0; i < values.Length; i++)
            {
                items.Add(ReadCell(values, i));
            }
        }
        return items;
    }

    /// <summary>One row of a MAP as a Fluid hash: with integer keys, keyed by those integers; else by their text.</summary>
    /// <remarks>
    /// ⚠ Since Fluid 3.0 (sebastienros/fluid#1267) a hash with TEXT keys is indexed only by text, as Liquid's is, so
    /// `m[1]` on a MAP whose keys reached the template as text ("1") found nothing, where up to 3.0.0-beta.9 the number
    /// was turned into the text and found it. A dictionary with integer keys is still indexed by number in Fluid 3.0
    /// (its own <see cref="DictionaryDictionaryFluidIndexable"/>, which turns a name back into the key), so a MAP with
    /// integer keys is handed over as one: `m[1]`, `m[k]` with k a number, and `m['1']` find key 1, as they did before.
    /// Iterating it gives [key, value] pairs with the key as text, as <see cref="ArrowMap"/> does. A NULL key is
    /// skipped and the first of two equal keys wins, as in <see cref="ArrowMap"/>; DuckDB allows neither anyway.
    /// </remarks>
    private static FluidValue MapValue(MapArray map, int row)
    {
        if (map.GetSlicedValues(row) is StructArray kv && kv.Fields.Count >= 2)
        {
            switch (kv.Fields[0])
            {
                case Int8Array k: return IntegerKeyed(kv, i => k.GetValue(i));
                case Int16Array k: return IntegerKeyed(kv, i => k.GetValue(i));
                case Int32Array k: return IntegerKeyed(kv, i => k.GetValue(i));
                case Int64Array k: return IntegerKeyed(kv, i => k.GetValue(i));
                case UInt8Array k: return IntegerKeyed(kv, i => k.GetValue(i));
                case UInt16Array k: return IntegerKeyed(kv, i => k.GetValue(i));
                case UInt32Array k: return IntegerKeyed(kv, i => k.GetValue(i));
                case UInt64Array k: return IntegerKeyed(kv, i => k.GetValue(i));
            }
        }
        return DictionaryValue.Create(new ArrowMap(map, row));
    }

    private static FluidValue IntegerKeyed<TKey>(StructArray kv, Func<int, TKey?> key) where TKey : struct
    {
        var entries = new Dictionary<TKey, object?>(kv.Length);
        for (int i = 0; i < kv.Length; i++)
        {
            if (key(i) is { } k)
            {
                entries.TryAdd(k, ReadCell(kv.Fields[1], i));
            }
        }
        return DictionaryValue.Create(new DictionaryDictionaryFluidIndexable(entries, Options));
    }

    /// <summary>A DATE's midnight, stamped UTC so nothing shifts it.</summary>
    /// <remarks>
    /// ⚠⚠ THE KIND IS THE WHOLE FIX, and it is not the knob it looks like. `Date32Array.GetDateTime` returns
    /// a DateTime with `Kind = Unspecified`, which Fluid resolves against the machine's LOCAL zone — so on a
    /// UTC+2 box `DATE '2026-09-01'` rendered as **`2026-08-31 22:00:00Z`**, the PREVIOUS DAY, and
    /// `fluid_replacement_query` would have spliced that wrong date into a statement.
    /// <para>⚠ `TemplateOptions.TimeZone` does NOT fix it — MEASURED, an Unspecified midnight renders
    /// identically under `TimeZoneInfo.Utc` and under the local zone, because the conversion happens where
    /// the DateTime is turned into a DateTimeOffset. Setting that option was the obvious one-line fix and it
    /// would have changed nothing.</para>
    /// <para>⚠ `DateOnly` is NOT the answer either: Fluid has no support for it, so it degrades to a
    /// <c>StringValue</c> rendering `09/01/2026` — culture-dependent, and it would reach the `sql` filter as
    /// a quoted STRING rather than a date. Both alternatives were measured before this one was chosen.</para>
    /// </remarks>
    private static object? AsUtc(DateTime? value) =>
        value is { } dt ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : null;

    // ⚠⚠ THE LOCAL ReadTimestamp IS GONE — it is `ArrowValueReader.ReadTimestamp` (Fabricator.Common) now,
    // and this is the one duplicate here that was worth removing rather than the one it looks like.
    //
    // It was a CHARACTER-FOR-CHARACTER copy of the bridge's, including the two explicit `(object)` casts,
    // and those casts are the fix for a defect that shipped for four months: without them C#'s conditional
    // operator unifies both branches to DateTimeOffset and the DateTime branch is converted straight back,
    // so a tz-less timestamp silently marshals as the wrong CLR type. A decision with that history must not
    // exist twice with two chances to drift.
    //
    // ⚠ Contrast ReadCell above, which is NOT substitutable and stays: it differs from
    // ArrowValueReader.ReadScalar on floats (the decimal ladder), blobs (hex, not byte[]), dates (the
    // DateTimeKind.Utc stamp) and every nested type — Fluid semantics, not generic unboxing. Replacing it
    // wholesale would revert three gated behaviours.

    // ------------------------------------------------------------------------------------------------
    // SQL quoting filters
    // ------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>{{ v | sql }}</c> — the value as a DuckDB SQL LITERAL, via the same <see cref="DuckSql.Literal"/>
    /// every in-tree SQL generator uses.
    /// </summary>
    /// <remarks>
    /// ⚠ An ALLOW-LIST, not an escaper: a value whose rendering is not provably safe is refused BY NAME
    /// rather than interpolated. That is the <c>fabricator_va_values</c> precedent, and it is why a list or
    /// an object reaching this filter is an error rather than a <c>ToString()</c>.
    /// <para>⚠⚠ EVERY temporal value renders as a <c>TIMESTAMPTZ</c> literal, whatever it started as:
    /// Fluid's date model is a single <c>DateTimeOffset</c>, so by the time the filter sees it a DATE, a
    /// TIMESTAMP and a TIMESTAMPTZ are indistinguishable. The INSTANT is preserved; the TYPE is not.</para>
    /// <para><b>⚠⚠ AND GETTING A DATE BACK OUT IS A SILENT TIMEZONE TRAP.</b> Anything that reads a
    /// TIMESTAMPTZ without NAMING a timezone reads it in the SESSION's timezone — <c>::DATE</c>,
    /// <c>::TIMESTAMP::DATE</c>, <c>date_trunc</c>, <c>strftime</c>, <c>extract</c> — so in a session west
    /// of UTC every one of them yields the PREVIOUS DAY, with no error. MEASURED under
    /// <c>America/New_York</c>. Two routes are safe and both are gated: name the zone
    /// (<c>({{ d | sql }} AT TIME ZONE 'UTC')::DATE</c>), or never build a TIMESTAMPTZ at all
    /// (<c>{{ d | date: '%Y-%m-%d' | sql }}::DATE</c>, which also needs no ICU). See
    /// docs/fluid-templating.md §7.4a.</para>
    /// </remarks>
    /// <param name="surface">What to NAME in the refusal — the <c>sql</c> filter by default, and
    /// <c>{% print sql_literal: true %}</c> when the print block borrows this. ⚠ Not cosmetic: a message
    /// naming a filter the author did not write sends them looking in the wrong place, which is the same
    /// defect the SELECT-only refusal had until the print block exposed it.</param>
    internal static string SqlLiteral(FluidValue input, TemplateContext ctx, string? surface = null)
    {
        surface ??= "the 'sql' filter";
        var clr = input is null or NilValue ? null : input.ToObjectValue(ctx);
        try
        {
            return DuckSql.Literal(clr);
        }
        catch (NotSupportedException)
        {
            throw new ArgumentException(
                $"fabricator: {surface} cannot render a {clr?.GetType().Name ?? "null"} as a SQL "
                + "literal — apply it to a number, a string, a boolean, a date/time or nil. For a list, loop "
                + "and quote each element.");
        }
    }
}

/// <summary>
/// The rows of one or more Arrow batches as a list Fluid's <see cref="ArrayValue"/> reads by index: row <c>i</c> is
/// made (an <see cref="ArrowStruct"/>, whose cells are read on access) the first time it is read and kept, so a
/// template that touches three rows of a million makes three (Fluid #1057, <c>IFluidArray</c>).
/// </summary>
/// <remarks>
/// ⚠ The batches must outlive every read, as for <see cref="ArrowStruct"/>: the caller owes their lifetime (an
/// input relation lives for the call; a query's batches for the render, <see cref="RowLease"/>). A read through
/// a released lease is REFUSED with a message rather than left to fail inside Apache.Arrow.
/// <para>⚠ Cells stay lazy too: a row is an <see cref="ArrowStruct"/>, so <c>{{ r[0].a }}</c> reads one cell of one
/// row. Only a nested STRUCT cell is copied (<see cref="EagerStruct"/>, via <c>ReadCell</c>).</para>
/// </remarks>
internal sealed class ArrowRowList : IReadOnlyList<FluidValue>
{
    private readonly IReadOnlyList<RecordBatch> _batches;
    private readonly RowLease? _lease;
    private readonly int[] _starts;
    private readonly List<IArrowArray>?[] _columns;
    private readonly FluidValue?[] _rows;

    internal ArrowRowList(IReadOnlyList<RecordBatch> batches, RowLease? lease = null)
    {
        _batches = batches;
        _lease = lease;
        _starts = new int[batches.Count];
        _columns = new List<IArrowArray>?[batches.Count];
        long total = 0;
        for (int b = 0; b < batches.Count; b++)
        {
            _starts[b] = (int)total;
            total += batches[b].Length;
        }
        if (total > int.MaxValue)
        {
            throw new InvalidOperationException($"{total} rows are more than a template can index.");
        }
        _rows = new FluidValue?[(int)total];
    }

    public int Count => _rows.Length;

    public FluidValue this[int index]
    {
        get
        {
            if ((uint)index >= (uint)_rows.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            _lease?.EnsureLive();
            return _rows[index] ??= Make(index);
        }
    }

    private FluidValue Make(int index)
    {
        // The batch holding the row: the last one starting at or before it.
        int b = System.Array.BinarySearch(_starts, index);
        if (b < 0)
        {
            b = ~b - 1;
        }
        // An empty batch shares its start with the next one; step to the one that holds rows.
        while (b + 1 < _starts.Length && _starts[b + 1] <= index)
        {
            b++;
        }
        var batch = _batches[b];
        // Hoisted per batch, not per row: batch.Arrays is an enumerable.
        var columns = _columns[b] ??= batch.Arrays.ToList();
        return DictionaryValue.Create(new ArrowStruct(batch.Schema.FieldsList, columns, index - _starts[b]));
    }

    public IEnumerator<FluidValue> GetEnumerator()
    {
        for (int i = 0; i < _rows.Length; i++)
        {
            yield return this[i];
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// The batches of one query result, kept alive while a template may read its rows and disposed when the render
/// that ran the query ends (<c>FluidRenderSession.Hold</c> / <c>ReleaseHeld</c>).
/// </summary>
/// <remarks>
/// ⚠ A row already made keeps reading the batch lazily (<see cref="ArrowStruct"/>), so a row value that escaped
/// its render would read disposed memory. Nothing hands one out of a render today — the render's scope is LOCAL
/// and its result is a string — and <see cref="EnsureLive"/> turns the remaining route (an indexed read of the
/// list itself) into a clear error.
/// </remarks>
internal sealed class RowLease
{
    private readonly List<RecordBatch> _batches;

    internal RowLease(List<RecordBatch> batches) => _batches = batches;

    internal IReadOnlyList<RecordBatch> Batches => _batches;

    internal bool Released { get; private set; }

    internal void EnsureLive()
    {
        if (Released)
        {
            throw new InvalidOperationException(
                "fabricator: the rows of a query were read after the render that ran the query ended; "
                + "a query's rows live for one render.");
        }
    }

    /// <summary>Disposes the batches. Idempotent.</summary>
    internal void Release()
    {
        if (Released)
        {
            return;
        }
        Released = true;
        foreach (var b in _batches)
        {
            b.Dispose();
        }
    }
}

/// <summary>
/// One row of a STRUCT — and, in a later slice, one row of a query result — exposed to a template: members by
/// NAME, and, for the case where no name is available, by ORDINAL.
/// </summary>
/// <remarks>
/// ⚠ The ordinal path costs nothing and is not a second mechanism: MEASURED, Fluid resolves <c>r[0]</c> by
/// asking <see cref="TryGetValue"/> for the key <c>"0"</c>, so an int-parse fallback IS index access. A field
/// genuinely NAMED <c>0</c> therefore wins over the ordinal, which is the right precedence — the data's own
/// names come first.
/// </remarks>
/// <remarks>
/// ⚠⚠ THIS IS THE LAZY FORM AND IT MUST NOT OUTLIVE ITS <see cref="RecordBatch"/>. It reads a member only
/// when asked, so anything that survives the batch has to be materialised through
/// <see cref="EagerStruct"/> instead — which is why <see cref="FluidValueModel.ReadCell"/> never returns one
/// of these. It exists as the SOURCE EagerStruct materialises from, so the two cannot drift on the lookup
/// rule (name, then an int-parse ordinal, then FALSE so Fluid can answer `.size` itself).
/// </remarks>
internal sealed class ArrowStruct : IFluidIndexable
{
    private readonly IReadOnlyList<IArrowArray> _columns;
    private readonly IReadOnlyList<Field> _fields;
    private readonly int _row;

    internal ArrowStruct(StructArray array, int row)
        : this(((StructType)array.Data.DataType).Fields, array.Fields, row)
    {
    }

    /// <summary>
    /// The shared form, and what makes a QUERY RESULT row (slice 3) the SAME type with the SAME lookup rule
    /// as a STRUCT cell — which is what docs/fluid-templating.md §6 settled: one type, not two.
    /// </summary>
    /// <remarks>⚠ <paramref name="columns"/> is hoisted by the caller on the row-per-batch path, so a large
    /// result does not allocate one list per row.</remarks>
    internal ArrowStruct(IReadOnlyList<Field> fields, IReadOnlyList<IArrowArray> columns, int row)
    {
        _fields = fields;
        _columns = columns;
        _row = row;
    }

    public int Count => _fields.Count;

    public IEnumerable<string> Keys => _fields.Select(f => f.Name);

    public bool TryGetValue(string name, out FluidValue value)
    {
        int i = -1;
        for (int k = 0; k < _fields.Count; k++)
        {
            if (string.Equals(_fields[k].Name, name, StringComparison.Ordinal))
            {
                i = k;
                break;
            }
        }
        if (i < 0 && int.TryParse(name, out var ordinal) && ordinal >= 0 && ordinal < _fields.Count)
        {
            i = ordinal;
        }
        if (i < 0)
        {
            // ⚠ FALSE, not a nil value: returning false is what lets Fluid answer `.size` and friends itself.
            // A member the struct really has SHADOWS those, which is the right way round.
            value = NilValue.Instance;
            return false;
        }
        var cell = FluidValueModel.ReadCell(_columns[i], _row);
        value = cell is null ? NilValue.Instance : FluidValue.Create(cell, FluidValueModel.Options);
        return true;
    }
}

/// <summary>One row of a MAP exposed to a template, by key. A non-string key renders through its own form. A MAP with
/// integer keys does not come here (<see cref="FluidValueModel"/>.MapValue): a text key is found only by text since
/// Fluid 3.0.</summary>
internal sealed class ArrowMap : IFluidIndexable
{
    private readonly List<KeyValuePair<string, object?>> _entries = new();

    internal ArrowMap(MapArray map, int row)
    {
        if (map.GetSlicedValues(row) is StructArray kv && kv.Fields.Count >= 2)
        {
            for (int i = 0; i < kv.Length; i++)
            {
                var key = FluidValueModel.ReadCell(kv.Fields[0], i);
                if (key is not null)
                {
                    _entries.Add(new KeyValuePair<string, object?>(
                        Convert.ToString(key, System.Globalization.CultureInfo.InvariantCulture)!,
                        FluidValueModel.ReadCell(kv.Fields[1], i)));
                }
            }
        }
    }

    public int Count => _entries.Count;

    public IEnumerable<string> Keys => _entries.Select(e => e.Key);

    public bool TryGetValue(string name, out FluidValue value)
    {
        foreach (var e in _entries)
        {
            if (string.Equals(e.Key, name, StringComparison.Ordinal))
            {
                value = e.Value is null ? NilValue.Instance : FluidValue.Create(e.Value, FluidValueModel.Options);
                return true;
            }
        }
        value = NilValue.Instance;
        return false;
    }
}
