// Expression parser for `$func(arg, kwarg=val)` substitutions in game text,
// plus director-stance `{key}` formatting (see FuncParserHelpers.SafeFormatMap).
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Atheriz.Core;
using Atheriz.Core.Objects.VerbConjugation;

namespace Atheriz.Core.Objects;

/// <summary>
/// Parses and executes `$`-expressions in message text: `$` opens a call,
/// `\` escapes the next char, `$$` is a literal `$`, and calls nested deeper
/// than <see cref="MaxNesting"/> are left unparsed. Calls run inside-out
/// (innermost first) with quoted args; unknown functions and errors echo the
/// raw text unless raising is requested.
/// Ships with actor-stance callables (`$you/$You/$obj/$conj/$pconj/$pron/$Pron`
/// etc.) plus director-stance `{key}` substitution. Each instance carries its
/// own callable table; the static <c>Parse</c> is the shared entry used by
/// <c>GameObject.Msg</c>.
/// </summary>
public partial class FuncParser
{
    public const char StartChar = '$';
    public const char EscapeChar = '\\';
    public const int MaxNesting = 20;
    public const int MaxMessageSize = 65536 * 2;

    public sealed class ParsingError : Exception
    {
        public ParsingError(string msg) : base(msg) { }
    }

    public sealed class ParserContext
    {
        public GameObject? Caller;
        public GameObject? Receiver;
        public IDictionary<string, object?>? Mapping;
        public bool RaiseErrors;
    }

    public sealed class ParsedFunc
    {
        public char Prefix = StartChar;
        public string FuncName = "";
        public List<object?> Args = new();
        public Dictionary<string, object?> Kwargs = new(StringComparer.Ordinal);
        // Raw source echo: FullStr holds `$name(` plus the executed text,
        // InFuncStr is unused at execution time (kept for the echo shape).
        public StringBuilder FullStr = new();
        public StringBuilder InFuncStr = new();
        public object? ExecReturn = "";
        public ParsedFunc(char prefix) { Prefix = prefix; FullStr.Append(prefix); }
        public ParsedFunc() { }
        public (string, List<object?>, Dictionary<string, object?>) Get() => (FuncName, Args, Kwargs);
        public override string ToString()
        {
            return FullStr.ToString() + InFuncStr.ToString();
        }
    }

    public delegate object? ParserCallable(string[] args, Dictionary<string, string> kwargs, ParserContext ctx, ParsedFunc raw);

    public static readonly Dictionary<string, ParserCallable> FuncParserCallables;
    public static readonly Dictionary<string, ParserCallable> ActorStanceCallables;
    // Guards cooperative mutation through the helpers below. Raw writes
    // straight to the tables still work (back-compat) but race readers; the
    // static Parse path snapshots under this lock, with a bounded retry for
    // legacy direct writes landing mid-copy.
    private static readonly Lock CallableLock = new();
    // Shared empty defaults: the static path and empty instance tables reuse
    // one immutable map instead of allocating an empty dictionary per message.
    private static readonly FrozenDictionary<string, object?> SharedEmptyDefaults =
        FrozenDictionary<string, object?>.Empty;
    // Cached actor snapshot: rebuilt only when the live table differs, so
    // repeat `$` messages share one read-only copy instead of copying the
    // table every time. The cached copy is never mutated after publication.
    private static Dictionary<string, ParserCallable>? _actorSnapshotCache;
    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex DirectorKeyRegex();
    // Cooperative custom-$func registration: locked, so pool-thread
    // parses never observe a half-mutated table.
    public static void AddFuncParserCallable(string name, ParserCallable fn)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(fn);
        lock (CallableLock) FuncParserCallables[name] = fn;
    }
    public static bool RemoveFuncParserCallable(string name)
    {
        lock (CallableLock) return FuncParserCallables.Remove(name);
    }
    public static void AddActorStanceCallable(string name, ParserCallable fn)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(fn);
        lock (CallableLock) ActorStanceCallables[name] = fn;
    }
    public static bool RemoveActorStanceCallable(string name)
    {
        lock (CallableLock) return ActorStanceCallables.Remove(name);
    }
    internal static Dictionary<string, ParserCallable> SnapshotActorStanceCallables()
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                lock (CallableLock)
                {
                    var live = ActorStanceCallables;
                    var cached = _actorSnapshotCache;
                    if (cached is not null && cached.Count == live.Count)
                    {
                        bool equal = true;
                        foreach (var kv in live)
                        {
                            if (!cached.TryGetValue(kv.Key, out var cv) || !ReferenceEquals(cv, kv.Value))
                            {
                                equal = false;
                                break;
                            }
                        }
                        if (equal)
                            return cached;
                    }
                    var fresh = new Dictionary<string, ParserCallable>(live, StringComparer.Ordinal);
                    _actorSnapshotCache = fresh;
                    return fresh;
                }
            }
            catch (InvalidOperationException) when (attempt < 64) { continue; }
        }
    }

    // Per-instance configuration and callable table.
    private readonly Dictionary<string, ParserCallable> _callables;
    private readonly char _startChar;
    private readonly char _escapeChar;
    private readonly int _maxNesting;
    private readonly IReadOnlyDictionary<string, object?> _defaultKwargs;

    static FuncParser()
    {
        FuncParserCallables = new Dictionary<string, ParserCallable>(StringComparer.Ordinal)
        {
            ["eval"] = (a,k,ctx,raw) => a.Length>0? SafePyEval(a[0]):"",
            ["toint"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; var ev = a.Length>0? SafePyEval(a[0]):a[0]; if(int.TryParse(ev?.ToString(), out var iv)) return iv; try{ var d=Convert.ToDouble(ev); return (int)d; }catch{ return ev?.ToString()??""; } },
            ["int2str"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; if(int.TryParse(a[0], out var n)) return FuncParserHelpers.Int2Str(n); return a[0]; },
            ["an"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; var s=a[0]??""; if(s.Length>0 && "aeiouyAEIOUY".Contains(s[0])) return $"an {s}"; return $"a {s}"; },
            ["add"] = (a,k,ctx,raw) => ApplyOp(a,k,ctx,"+"),
            ["sub"] = (a,k,ctx,raw) => ApplyOp(a,k,ctx,"-"),
            ["mult"] = (a,k,ctx,raw) => ApplyOp(a,k,ctx,"*"),
            ["div"] = (a,k,ctx,raw) => ApplyOp(a,k,ctx,"/"),
            ["round"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; if(!double.TryParse(a[0], out var d)) return ""; int sig=0; if(a.Length>1) int.TryParse(a[1], out sig); var r=Math.Round(d,sig); if(sig==0) return ((int)r).ToString(); return r.ToString(System.Globalization.CultureInfo.InvariantCulture); },
            ["random"] = (a,k,ctx,raw) => { var rnd=Random.Shared; if(a.Length==0) return rnd.Next(0,2); if(a.Length==1){ if(a[0].Contains('.')){ double.TryParse(a[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mx); return rnd.NextDouble()*mx; } int.TryParse(a[0], out var mx2); return (int)rnd.NextInt64(0, (long)mx2+1); } { double.TryParse(a[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mn); double.TryParse(a[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mx); bool isFloat=a[0].Contains('.')||a[1].Contains('.'); if(isFloat) return mn + (mx-mn)*rnd.NextDouble(); return (int)rnd.NextInt64((int)mn,(long)(int)mx+1); } },
            ["randint"] = (a,k,ctx,raw) => { var rnd=Random.Shared; if(a.Length==0) return rnd.Next(0,2); if(a.Length==1){ int.TryParse(a[0], out var mx2); return (int)rnd.NextInt64(0, (long)mx2+1); } int.TryParse(a[0], out var mn2); int.TryParse(a[1], out var mx3); return (int)rnd.NextInt64(mn2,(long)mx3+1); },
            ["choice"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; var rnd=Random.Shared;
                if(a.Length==1){ var single=a[0].Trim(); if(single.StartsWith("[", StringComparison.Ordinal)&&single.EndsWith("]", StringComparison.Ordinal)){ try{ var inner=single.Substring(1,single.Length-2); var items=inner.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s=>s.Trim()).ToArray(); if(items.Length>0) return items[rnd.Next(items.Length)].Trim('\'','"'); }catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed ParsedFunc.Choice: {logEx.Message}", "ParsedFunc"); } } try{
                        var conv = FuncParserHelpers.SafeConvertToTypes([FuncParserHelpers.PyConverter], new object?[]{single}, new Dictionary<string,object?>(), raiseErrors: ctx.RaiseErrors); if(conv.args.Length>0 && conv.args[0] is System.Collections.IEnumerable en && !(conv.args[0] is string)){ var list=en.Cast<object?>().ToArray(); if(list.Length>0) return list[rnd.Next(list.Length)]?.ToString()??""; } }catch{ if(ctx.RaiseErrors) throw; }
                } else {
                    // Multi-arg: convert each arg through the literal converter, then pick one.
                    var converters = Enumerable.Repeat(FuncParserHelpers.PyConverter, a.Length).ToArray();
                    var conv = FuncParserHelpers.SafeConvertToTypes(converters, a.Cast<object?>().ToArray(), new Dictionary<string,object?>(), raiseErrors: ctx.RaiseErrors);
                    // A failed conversion either threw (raising mode) or passed through; pick from the results.
                    var list = conv.args.Select(o=> o?.ToString() ?? "").ToArray();
                    if(list.Length>0) return list[rnd.Next(list.Length)];
                }
                return a[rnd.Next(a.Length)]; },
            ["pad"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; string t=a[0]??""; int w = ResolveWidth(a, k); string al="c"; if(k.TryGetValue("align", out var alv)) al=alv; else if(a.Length>2) al=a[2]; string fc=" "; if(k.TryGetValue("fillchar", out var fcv)) fc=fcv; else if(a.Length>3) fc=a[3]; return FuncParserHelpers.Pad(t,w,al,fc); },
            ["crop"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; string t=a[0]??""; int w = ResolveWidth(a, k); string suffix="[...]"; if(k.TryGetValue("suffix", out var sv)) suffix=sv; else if(a.Length>2) suffix=a[2]; return FuncParserHelpers.Crop(t,w,suffix); },
            ["space"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; long wLong=1; bool parsed = long.TryParse(a[0], out wLong); if(!parsed) wLong=1; if(wLong<0) wLong=1; wLong=Math.Min(wLong, FuncParserHelpers.MaxTextWidth); return new string(' ', (int)wLong); },
            ["just"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"f"),
            ["ljust"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"l"),
            ["rjust"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"r"),
            ["cjust"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"c"),
            ["justify"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"f"),
            ["justify_left"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"l"),
            ["justify_right"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"r"),
            ["justify_center"] = (a,k,ctx,raw) => JustifyHelper(a,k,ctx,"c"),
            ["clr"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; string start="", text="", end=""; if(a.Length>1){ start=a[0]; text=a.Length>1?a[1]:""; end=a.Length>2?a[2]:""; } else { text=a[0]; start=k.TryGetValue("start", out var sv)?sv:""; end=k.TryGetValue("end", out var ev2)?ev2:""; } start=string.IsNullOrEmpty(start)?"":("|"+start); end=string.IsNullOrEmpty(end)?(string.IsNullOrEmpty(start)?"":"|n"):("|"+end); return $"{start}{text}{end}"; },
            ["pluralize"] = (a,k,ctx,raw) => { if(a.Length==0) return ""; // Bad numbers throw only when raising; otherwise the singular echoes back.
                bool raise = ctx.RaiseErrors;
                if(a.Length>2){ var singular=a[0]??""; var number=a[1]; var plural=a[2]??""; if(!int.TryParse(number?.ToString(), out var nNum)){ if(raise) throw new ParsingError($"pluralize: number '{number}' not an integer"); return singular; } int nn=Math.Abs(nNum); return nn==0||nn==1? singular : plural; }
                if(a.Length>1){ var singular=a[0]??""; var number=a[1]; if(number is null || string.IsNullOrEmpty(number.ToString())){ if(raise) throw new ParsingError($"pluralize: number '{number}' not an integer"); return singular; } if(!int.TryParse(number.ToString(), out var n2)){ if(raise) throw new ParsingError($"pluralize: number '{number}' not an integer"); return singular; } int nn2=Math.Abs(n2); return nn2==0||nn2==1? singular : (singular+"s"); } return a[0]??""; },
        };

        ActorStanceCallables = new Dictionary<string, ParserCallable>(StringComparer.Ordinal)
        {
            ["you"] = HandleYou,
            ["You"] = HandleYou,
            ["your"] = HandleYour,
            ["Your"] = HandleYour,
            ["obj"] = HandleYou,
            ["Obj"] = HandleYou,
            ["conj"] = HandleConj,
            ["pconj"] = HandlePConj,
            ["pron"] = HandlePron,
            ["Pron"] = HandlePron,
        };
        foreach (var kv in FuncParserCallables) ActorStanceCallables[kv.Key] = kv.Value;
    }

    private static string? ApplyOp(string[] a, Dictionary<string,string> k, ParserContext ctx, string op)
    {
        if(a.Length<2) return "";
        double v1 = 0, v2 = 0;
        bool bothNumeric = double.TryParse(a[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v1) && double.TryParse(a[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v2);
        if(bothNumeric)
        {
            // Double division by zero yields Infinity/NaN, never throws —
            // guard explicitly so chat never renders non-numeric output.
            if (op == "/" && v2 == 0)
            {
                if (ctx.RaiseErrors) throw new ParsingError("division by zero");
                return "";
            }
            try{
                double res = op=="+"?v1+v2: op=="-"?v1-v2: op=="*"?v1*v2: op=="/"?v1/v2:0;
                // Overflow renders as Infinity (like division by zero does),
                // so chat never renders it.
                if (!double.IsFinite(res))
                {
                    if (ctx.RaiseErrors) throw new ParsingError("arithmetic overflow");
                    return "";
                }
                if(op!="/" && !a[0].Contains('.') && !a[1].Contains('.') && a[0].Trim().All(c=>char.IsDigit(c)||c=='-' ) && a[1].Trim().All(c=>char.IsDigit(c)||c=='-')) return ((long)res).ToString();
                return res.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }catch{ return ctx.RaiseErrors? throw new ParsingError("op failed"): ""; }
        }
        if(op=="+" ) return (a[0]??"") + (a[1]??"");
        return "";
    }
    private static int ResolveWidth(string[] a, Dictionary<string, string> k, int dflt = 78)
    {
        if (k.TryGetValue("width", out var ws) && long.TryParse(ws, out var wl)) return (int)Math.Min(wl, FuncParserHelpers.MaxTextWidth);
        if (a.Length > 1 && long.TryParse(a[1], out var wl2)) return (int)Math.Min(wl2, FuncParserHelpers.MaxTextWidth);
        return dflt;
    }
    private static string JustifyHelper(string[] a, Dictionary<string,string> k, ParserContext ctx, string defAlign)
    {
        if(a.Length==0) return "";
        string text=a[0]??""; int width = ResolveWidth(a, k); string align=defAlign; int indent=0;
        if(k.TryGetValue("align", out var alv)) align=alv; else if(a.Length>2) align=a[2];
        if(k.TryGetValue("indent", out var ivs) && int.TryParse(ivs, out var ivi)) indent=ivi; else if(a.Length>3 && int.TryParse(a[3], out var ivi2)) indent=ivi2;
        indent = Math.Max(0, Math.Min(indent, width));
        return FuncParserHelpers.Justify(text, width, align, indent);
    }
    private static string SafePyEval(string s)
    {
        s=s.Trim();
        if(string.IsNullOrEmpty(s)) return "";
        // Try the literal/arithmetic converters first, then plain number parses.
        try{
            var conv = FuncParserHelpers.SafeConvertToTypes([FuncParserHelpers.PyConverter], new object?[]{s}, new Dictionary<string,object?>(), raiseErrors: true);
            var v = conv.args[0];
            if(v is int i) return i.ToString();
            if(v is double d) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if(v is string str) return str;
            if(v is System.Collections.IList list) return "["+string.Join(",", list.Cast<object?>())+"]";
            return v?.ToString()??"";
        }catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed ParsedFunc.SafePyEval: {logEx.Message}", "ParsedFunc"); }
        if(int.TryParse(s, out var i2)) return i2.ToString();
        if(double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d2)) return d2.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if(s.StartsWith("[", StringComparison.Ordinal)&&s.EndsWith("]", StringComparison.Ordinal)) return s;
        try{ return FuncParserHelpers.SafeArithEval(s).ToString(System.Globalization.CultureInfo.InvariantCulture); }catch{ return s; }
    }

    private static GameObject? ResolveMappedActor(IDictionary<string, object?>? mapping, string? key, GameObject? fallback) => key is not null && mapping is not null && mapping.TryGetValue(key, out var m) && m is GameObject go ? go : fallback;
    private static string? ResolveGender(GameObject? obj) => obj is null ? null : obj is IGenderProvider gp ? gp.GetGender() : obj.Gender;

    private static object? HandleYou(string[] args, Dictionary<string,string> kwargs, ParserContext ctx, ParsedFunc raw)
    {
        GameObject? caller = ResolveMappedActor(ctx.Mapping, args is [var a0, ..] ? a0 : null, ctx.Caller);
        if (caller is null || ctx.Receiver is null)
        {
            if(ctx.RaiseErrors) throw new ParsingError("No caller or receiver supplied to $you callable.");
            return raw.ToString();
        }
        bool cap = false;
        if (raw.FuncName == "You" || raw.FuncName == "Obj") cap = true;
        if (kwargs.TryGetValue("capitalize", out var capStr)) cap = capStr.Equals("true", StringComparison.OrdinalIgnoreCase) || capStr=="1";
        if (caller == ctx.Receiver) return cap? "You":"you";
        return caller.GetDisplayName(ctx.Receiver);
    }
    private static object? HandleYour(string[] args, Dictionary<string,string> kwargs, ParserContext ctx, ParsedFunc raw)
    {
        GameObject? caller = ResolveMappedActor(ctx.Mapping, args is [var a0, ..] ? a0 : null, ctx.Caller);
        if (caller is null || ctx.Receiver is null)
        {
            if(ctx.RaiseErrors) throw new ParsingError("No caller or receiver supplied to $your callable.");
            return raw.ToString();
        }
        bool cap = false;
        if (raw.FuncName == "Your") cap = true;
        if (kwargs.TryGetValue("capitalize", out var capStr)) cap = capStr.Equals("true", StringComparison.OrdinalIgnoreCase) || capStr=="1";
        if (caller == ctx.Receiver) return cap? "Your":"your";
        var name = caller.GetDisplayName(ctx.Receiver);
        return $"{name}'s";
    }

    private static object? HandleConj(string[] args, Dictionary<string,string> kwargs, ParserContext ctx, ParsedFunc raw)
    {
        if(args.Length==0) return "";
        if(ctx.Caller is null || ctx.Receiver is null)
        {
            if(ctx.RaiseErrors) throw new ParsingError("No caller/receiver supplied to $conj callable");
            return raw.ToString();
        }
        var verb = args[0]??"";
        GameObject? obj;
        if (args.Length > 1 && ctx.Mapping is not null)
        {
            // An explicit key against a present mapping that lacks it is a
            // misspelling, not the caller: stay visible instead of silently
            // conjugating for the caller.
            var key = args[1];
            if (!ctx.Mapping.TryGetValue(key, out var mv) || mv is not GameObject mgo)
            {
                if (ctx.RaiseErrors) throw new ParsingError($"conj: unknown actor '{key}'");
                return raw.ToString();
            }
            obj = mgo;
        }
        else obj = ctx.Caller;
        var (second, third) = Conjugate.VerbActorStanceComponents(verb, plural:false);
        return obj == ctx.Receiver ? second : third;
    }
    private static object? HandlePConj(string[] args, Dictionary<string,string> kwargs, ParserContext ctx, ParsedFunc raw)
    {
        if(args.Length==0) return "";
        if(ctx.Caller is null || ctx.Receiver is null)
        {
            if(ctx.RaiseErrors) throw new ParsingError("No caller/receiver supplied to $conj callable");
            return raw.ToString();
        }
        var verb = args[0]??"";
        GameObject? obj;
        if (args.Length > 1 && ctx.Mapping is not null)
        {
            var key = args[1];
            if (!ctx.Mapping.TryGetValue(key, out var mv) || mv is not GameObject mgo)
            {
                if (ctx.RaiseErrors) throw new ParsingError($"pconj: unknown actor '{key}'");
                return raw.ToString();
            }
            obj = mgo;
        }
        else obj = ctx.Caller;
        bool plural=false;
        if(obj is not null)
        {
            string? g = ResolveGender(obj);
            if(!string.IsNullOrEmpty(g)) plural = g.Equals("plural", StringComparison.OrdinalIgnoreCase);
        }
        var (second, third) = Conjugate.VerbActorStanceComponents(verb, plural:plural);
        return obj == ctx.Receiver ? second : third;
    }
    private static object? HandlePron(string[] args, Dictionary<string,string> kwargs, ParserContext ctx, ParsedFunc raw)
    {
        if(args.Length==0) return "";
        var pronoun = args[0]??"";
        List<string> options = [];
        for(int i=1;i<args.Length;i++) options.Add(args[i]??"");
        GameObject? obj = ctx.Caller;
        if(options.Count>0 && ctx.Mapping is not null && ctx.Mapping.ContainsKey(options[^1]))
        {
            var last = options[^1];
            if(ctx.Mapping[last] is GameObject go) obj = go;
            options.RemoveAt(options.Count-1);
        }
        object? optObj = null;
        if(options.Count==1) optObj = options[0];
        else if(options.Count>1) optObj = options;
        string? defaultGender = "neutral";
        if(obj is not null){
            string? g = ResolveGender(obj);
            if(!string.IsNullOrEmpty(g)) defaultGender = g;
        }
        string defaultViewpoint = "2nd person";
        if(kwargs.TryGetValue("viewpoint", out var vp)) defaultViewpoint = vp;
        var (firstSecond, third) = Pronouns.PronounToViewpoints(pronoun, optObj, null, defaultGender, defaultViewpoint);
        bool cap = false;
        if(raw.FuncName=="Pron") cap=true;
        if(cap){ firstSecond = Capitalize(firstSecond); third=Capitalize(third); }
        return obj == ctx.Receiver ? firstSecond : third;
    }
    private static string Capitalize(string s) => string.IsNullOrEmpty(s)?s: char.ToUpperInvariant(s[0]) + (s.Length>1? s[1..]: "");


    // Constructors. Each public ctor copies its table (later caller-side
    // mutation must not rewire a live parser) and stores the scalars.
    // Game callables use the ParserCallable shape directly — explicit
    // lambdas, no signature sniffing.
    public FuncParser(IReadOnlyDictionary<string, ParserCallable> callables, char startChar = StartChar, char escapeChar = EscapeChar, int maxNesting = MaxNesting, IDictionary<string, object?>? defaultKwargs = null)
    {
        _callables = new Dictionary<string, ParserCallable>(callables, StringComparer.Ordinal);
        _startChar = startChar;
        _escapeChar = escapeChar;
        _maxNesting = maxNesting;
        if (defaultKwargs is null || defaultKwargs.Count == 0)
            _defaultKwargs = SharedEmptyDefaults;
        else
            _defaultKwargs = new Dictionary<string, object?>(defaultKwargs, StringComparer.Ordinal);
    }

    // Empty table: every `$...` echoes back unparsed.
    public FuncParser() : this(new Dictionary<string, ParserCallable>(StringComparer.Ordinal)) {}

    public IReadOnlyDictionary<string, ParserCallable> Callables => _callables;
    public char StartCharProp => _startChar;
    public char EscapeCharProp => _escapeChar;
    public int MaxNestingProp => _maxNesting;
    public IReadOnlyDictionary<string, object?> DefaultKwargs => _defaultKwargs;

    // Runs one parsed call: merges kwargs, builds the context, invokes.
    // Single engine behind the public Execute and the parser loop below.
    public object? Execute(ParsedFunc pf, bool raiseErrors = false, IDictionary<string, object?>? reservedKwargs = null)
        => ExecuteCall(_callables, _defaultKwargs, this, pf, raiseErrors, reservedKwargs);

    internal static object? ExecuteCall(IReadOnlyDictionary<string, ParserCallable> callables, IReadOnlyDictionary<string, object?> defaultKwargs, FuncParser? owner, ParsedFunc pf, bool raiseErrors, IDictionary<string, object?>? reservedKwargs)
    {
        var funcname = pf.FuncName;
        if (!callables.TryGetValue(funcname, out var func))
        {
            if(raiseErrors) throw new ParsingError($"Unknown parsed function '{pf}' (available: {string.Join(", ", callables.Keys.Select(k=>"'"+k+"'"))})");
            return pf.ToString();
        }
        int argCount = pf.Args.Count;
        var argsStr = new string[argCount];
        for (int i = 0; i < argCount; i++)
            argsStr[i] = pf.Args[i]?.ToString() ?? "";
        // Precedence: defaults, then parsed kwargs, then reserved, then funcparser/raise_errors.
        // A single string-kwargs map is built directly; the context resolves
        // the same precedence without a second object-valued merge.
        int reservedCount = reservedKwargs?.Count ?? 0;
        var kwargsStr = new Dictionary<string, string>(defaultKwargs.Count + pf.Kwargs.Count + reservedCount + 2, StringComparer.Ordinal);
        foreach(var kv in defaultKwargs) kwargsStr[kv.Key]=kv.Value?.ToString() ?? "";
        foreach(var kv in pf.Kwargs) kwargsStr[kv.Key]=kv.Value?.ToString() ?? "";
        // Reserved entries are folded in last so they take precedence.
        if(reservedKwargs is not null) foreach(var kv in reservedKwargs) kwargsStr[kv.Key]=kv.Value?.ToString() ?? "";
        kwargsStr["funcparser"]=owner?.ToString() ?? "";
        kwargsStr["raise_errors"]=raiseErrors.ToString();
        // Context objects come from the same precedence chain.
        var ctx = new ParserContext{ RaiseErrors=raiseErrors };
        if(TryResolveContextValue("caller", defaultKwargs, pf.Kwargs, reservedKwargs, out var co) && co is GameObject gco) ctx.Caller=gco;
        if(TryResolveContextValue("receiver", defaultKwargs, pf.Kwargs, reservedKwargs, out var ro) && ro is GameObject gro) ctx.Receiver=gro;
        if(TryResolveContextValue("mapping", defaultKwargs, pf.Kwargs, reservedKwargs, out var mo) && mo is IDictionary<string, object?> md) ctx.Mapping=md;
        // Callables take string kwargs; live objects travel via the context.
        try
        {
            var ret = func(argsStr, kwargsStr, ctx, pf);
            return ret;
        }
        catch (ParsingError)
        {
            if(raiseErrors) throw;
            return pf.ToString();
        }
        catch (Exception)
        {
            // Non-raising mode: fall through to echoing the raw call.
            if(raiseErrors) throw;
            return pf.ToString();
        }
    }

    private static bool TryResolveContextValue(string key, IReadOnlyDictionary<string, object?> defaults, Dictionary<string, object?> parsed, IDictionary<string, object?>? reserved, out object? value)
    {
        if (reserved is not null && reserved.TryGetValue(key, out value))
            return true;
        if (parsed.TryGetValue(key, out value))
            return true;
        if (defaults.TryGetValue(key, out value))
            return true;
        value = null;
        return false;
    }

    // Full parse: renders to a string, or hands back the raw call result when returnStr is false.
    public object? Parse(string? text, bool raiseErrors = false, bool escape = false, bool strip = false, bool returnStr = true, IDictionary<string, object?>? reservedKwargs = null)
    {
        if (text is null) return "";
        // Oversize input honors raiseErrors like every other parse failure:
        // non-raising mode echoes the raw text instead of throwing.
        if (text.Length > MaxMessageSize)
        {
            if (raiseErrors) throw new ParsingError($"Input too long ({text.Length} chars)");
            return text;
        }
        if (string.IsNullOrEmpty(text)) return text;
        // Reserved kwargs (caller/receiver/mapping) flow into every call's context.
        return ParseInternal(text, raiseErrors, escape, strip, returnStr, reservedKwargs, _callables, _startChar, _escapeChar, _maxNesting, _defaultKwargs, this);
    }
    // Convenience overload packing caller/receiver/mapping into reserved kwargs.
    public object? Parse(string? text, GameObject? caller, GameObject? receiver, IDictionary<string, object?>? mapping, bool raiseErrors = false, bool escape = false, bool strip = false, bool returnStr = true)
    {
        Dictionary<string, object?>? reserved = null;
        if (caller is not null || receiver is not null || mapping is not null)
        {
            reserved = new Dictionary<string, object?>(StringComparer.Ordinal);
            if(caller is not null) reserved["caller"]=caller;
            if(receiver is not null) reserved["receiver"]=receiver;
            if(mapping is not null) reserved["mapping"]=mapping;
        }
        var res = Parse(text, raiseErrors, escape, strip, returnStr, reserved);
        return res;
    }
    public object? ParseToAny(string? text, bool raiseErrors = false, bool escape = false, bool strip = false, IDictionary<string, object?>? reservedKwargs = null)
        => Parse(text, raiseErrors, escape, strip, false, reservedKwargs);

    // Static entry used by GameObject.Msg: runs actor-stance `$` calls, then `{key}` substitution.
    public static string Parse(string? text, GameObject? actor, GameObject? receiver, IDictionary<string, object?>? mapping, bool raiseErrors = false, bool escape = false, bool strip = false)
    {
        if (text is null) return "";
        if (text.Length > MaxMessageSize)
        {
            if (raiseErrors) throw new ParsingError($"Input too long ({text.Length} chars)");
            return text;
        }
        if (string.IsNullOrEmpty(text)) return text;
        bool hasFunc = text.Contains(StartChar);
        bool hasDirector = mapping is not null && text.Contains('{') && text.Contains('}');
        if (!hasFunc && !hasDirector) return text;
        string afterFunc = text;
        if(hasFunc){
            // Actor-stance `$` pass over a snapshot of the shared static
            // table: game code registering a custom $func mid-parse
            // must not tear the reader. The snapshot is shared until the
            // table changes, and empty defaults are a single immutable map.
            Dictionary<string, object?>? reserved = null;
            if(actor is not null || receiver is not null || mapping is not null)
            {
                reserved = new Dictionary<string, object?>(StringComparer.Ordinal);
                if(actor is not null) reserved["caller"]=actor;
                if(receiver is not null) reserved["receiver"]=receiver;
                if(mapping is not null) reserved["mapping"]=mapping;
            }
            var obj = ParseInternal(text, raiseErrors, escape, strip, true, reserved, SnapshotActorStanceCallables(), StartChar, EscapeChar, MaxNesting, SharedEmptyDefaults);
            afterFunc = obj?.ToString() ?? "";
        }
        if (hasDirector && mapping is not null)
        {
            afterFunc = FormatDirector(afterFunc, mapping, receiver);
        }
        return afterFunc;
    }
    public static string Parse(string? text, IDictionary<string, object?>? mapping, bool raiseErrors = false)
        => Parse(text, null, null, mapping, raiseErrors);

    // Director-stance `{key}` substitution without copying the whole mapping:
    // each referenced key converts on demand, matching the previous
    // display-map semantics (GameObject to display name, null to "", missing
    // to the literal `{key}`).
    private static string FormatDirector(string template, IDictionary<string, object?> mapping, GameObject? receiver)
    {
        return DirectorKeyRegex().Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (!mapping.TryGetValue(key, out var v))
                return m.Value;
            if (v is GameObject go)
                return receiver is not null ? go.GetDisplayName(receiver) : go.Name;
            return v?.ToString() ?? "";
        });
    }

    // Common engine behind the instance and static entries. Owner is the
    // instance the call came through (null on the static path, which has no
    // instance); the same reference is threaded into merged kwargs so
    // callables see one consistent value.
    private static object? ParseInternal(string str, bool raiseErrors, bool escapeMode, bool stripMode, bool returnStr, IDictionary<string, object?>? reservedKwargs, IReadOnlyDictionary<string, ParserCallable> callables, char startChar, char escapeChar, int maxNesting, IReadOnlyDictionary<string, object?> defaultKwargs, FuncParser? owner = null)
    {
        return new RecursiveParser(str, raiseErrors, escapeMode, stripMode, returnStr, reservedKwargs, callables, startChar, escapeChar, maxNesting, defaultKwargs, owner).Run();
    }

    // Recursive-descent parser. Each open `$name(` becomes a Frame; a nested
    // `$` recurses instead of pushing onto a manual stack. Echo text (the raw
    // source of a call, used when it stays unparsed) is appended at the same
    // points as the previous char-loop scanner, so unknown-func echo is
    // byte-identical (pinned by FuncParserCharacterizationTests).
    // Two accepted divergences from the previous scanner, both unpinned and
    // unreachable from production (no src callers use returnStr:false):
    // consecutive top-level calls stringify in order ("12"; the old code
    // leaked the first result as a phantom arg and returned raw 1), and a
    // trailing `$$`/escape after a pure call keeps the result ("4$"; the
    // old code silently dropped it).
    private sealed class RecursiveParser
    {
        readonly string str;
        readonly bool raiseErrors, escapeMode, stripMode, returnStr;
        readonly IDictionary<string, object?>? reservedKwargs;
        readonly IReadOnlyDictionary<string, ParserCallable> callables;
        readonly char startChar, escapeChar;
        readonly int maxNesting;
        readonly IReadOnlyDictionary<string, object?> defaultKwargs;
        readonly FuncParser? owner;
        int pos;
        readonly StringBuilder outTop = new();
        object? topPending;
        bool sawTopLiteral;

        // One open `$name(` frame: the call currently being accumulated.
        sealed class Frame
        {
            public string Name = "";
            public readonly List<object?> Args = new();
            public readonly Dictionary<string, object?> Kwargs = new(StringComparer.Ordinal);
            public readonly StringBuilder Echo = new();
            public StringBuilder Text = new();
            public object? Pending;
            public int Quoted = -1;
            public string QuotedChar = "";
            public bool QuotedSeen = false;
            public int Paren, Square, Curly;
            public string CurrentKwarg = "";
            public Frame(char start) { Echo.Append(start); }
        }

        internal RecursiveParser(string str, bool raiseErrors, bool escapeMode, bool stripMode, bool returnStr, IDictionary<string, object?>? reservedKwargs, IReadOnlyDictionary<string, ParserCallable> callables, char startChar, char escapeChar, int maxNesting, IReadOnlyDictionary<string, object?> defaultKwargs, FuncParser? owner)
        {
            this.str = str; this.raiseErrors = raiseErrors; this.escapeMode = escapeMode; this.stripMode = stripMode; this.returnStr = returnStr;
            this.reservedKwargs = reservedKwargs; this.callables = callables; this.startChar = startChar; this.escapeChar = escapeChar;
            this.maxNesting = maxNesting; this.defaultKwargs = defaultKwargs; this.owner = owner;
        }

        internal object? Run()
        {
            sawTopLiteral = returnStr;
            int n = str.Length;
            bool escapedTop = false;
            while (pos < n)
            {
                char ch = str[pos];
                if (escapedTop) { outTop.Append(ch); escapedTop = false; pos++; continue; } // Escaped char: emit literally.
                if (ch == escapeChar) { if (pos + 1 >= n) { outTop.Append(ch); pos++; continue; } escapedTop = true; pos++; continue; } // Backslash escapes the next char; a trailing lone one emits as-is.
                if (ch == startChar && pos + 1 < n && str[pos + 1] == startChar) { outTop.Append(startChar); pos += 2; continue; } // `$$` is a literal `$`.
                if (ch == startChar) { ParseTopCall(); continue; } // A lone `$` always opens a call.
                outTop.Append(ch); sawTopLiteral = true; pos++; continue; // Ordinary char.
            }
            // End of input. Top level keeps no leftover text (literals append
            // straight to outTop), so only the pending call result matters:
            // it joins the output when literal text was seen.
            string pendStr = topPending?.ToString() ?? "";
            if (pendStr != "" && sawTopLiteral) outTop.Append(pendStr);
            if (!returnStr && pendStr != "" && outTop.Length == 0) return topPending; // returnStr:false hands back the raw result when the output is just the call.
            return outTop.ToString();
        }

        void ParseTopCall()
        {
            var frame = new Frame(startChar);
            pos++; // consume $
            var (closed, _, echo) = ParseFrame(frame, 1);
            if (!closed) outTop.Append(echo); // Unclosed input echoes its raw source.
            // A closed frame already settled its result into outTop/topPending.
        }

        // Parses one `$name(...` frame. Returns (closed, value, echo): a frame
        // closed by `)` carries the executed result; input ending mid-frame
        // returns closed:false with the raw source (echo+text+pending) so the
        // caller echoes it verbatim. Pile-ups of unclosed frames echo in input
        // order instead of inside-out; that path was never pinned by tests.
        (bool Closed, object? Value, string Echo) ParseFrame(Frame f, int depth)
        {
            int n = str.Length;
            bool escaped = false;
            while (pos < n)
            {
                char ch = str[pos];
                if (escaped) { f.Text.Append(ch); escaped = false; pos++; continue; } // Escaped char: emit literally.
                if (ch == escapeChar) { if (pos + 1 >= n) { f.Text.Append(ch); pos++; continue; } escaped = true; pos++; continue; } // Backslash escapes the next char; a trailing lone one emits as-is.
                if (ch == startChar && pos + 1 < n && str[pos + 1] == startChar) { f.Text.Append(startChar); pos += 2; continue; } // `$$` is a literal `$`.
                if (ch == startChar && f.Quoted < 0)
                {
                    // Nested `$` outside quotes opens an inner call, evaluated first (inside-out).
                    if (depth >= maxNesting)
                    {
                        // Too deep: leave the `$` as literal text (or throw when raising).
                        if (raiseErrors) throw new ParsingError($"Only allows for parsing nesting function defs to a max depth of {maxNesting}.");
                        f.Text.Append(ch); pos++; continue;
                    }
                    FlushPending(f);
                    string outerText = f.Text.ToString();
                    f.Text.Clear(); f.QuotedSeen = false;
                    pos++; // consume $
                    var child = new Frame(startChar);
                    var (closed, value, echo) = ParseFrame(child, depth + 1);
                    if (!closed) return (false, null, f.Echo.ToString() + f.Text.ToString() + (f.Pending?.ToString() ?? "") + echo);
                    if (outerText.Length > 0) { f.Text.Append(outerText).Append(value?.ToString() ?? ""); f.Pending = null; } // A nested result beside literal text merges into text ...
                    else { f.Text.Clear(); f.Pending = value; } // ... alone it stays a raw pending value.
                    continue;
                }
                if (ch != ',' && ch != ')' && ch != '=') FlushPending(f); // Ordinary chars absorb a pending nested result, except at separators where it stays addressable.
                if (ch == '"' || ch == '\'')
                {
                    // Quotes: the quote chars are dropped; contents stay verbatim.
                    if (f.Quoted >= 0)
                    {
                        if (ch.ToString() == f.QuotedChar)
                        {
                            if (f.Quoted == 0) { if (f.Text.Length > 0) f.Text.Remove(0, 1); f.Quoted = -1; f.QuotedChar = ""; }
                            else if (f.Quoted > 0) { f.Text.Remove(f.Quoted, 1); f.Quoted = -1; f.QuotedChar = ""; }
                            else { f.Quoted = -1; f.QuotedChar = ""; }
                        }
                        else f.Text.Append(ch);
                    }
                    else { f.Text.Append(ch); f.Quoted = f.Text.Length - 1; f.QuotedChar = ch.ToString(); f.QuotedSeen = true; }
                    pos++; continue;
                }
                if (f.Quoted >= 0) { f.Text.Append(ch); pos++; continue; } // Inside quotes, everything is literal.
                if (ch == '(')
                {
                    // The first `(` ends the function name, taken verbatim; deeper ones are literal.
                    if (f.Name == "") { f.Name = f.Text.ToString(); f.Echo.Append(f.Name).Append(ch); f.Text.Clear(); } else f.Text.Append(ch);
                    f.Paren++; pos++; continue;
                }
                if (ch == '[' || ch == ']') { f.Text.Append(ch); f.Square += ch == ']' ? -1 : 1; pos++; continue; } // Brackets are literal; depth is tracked so separators inside them stay literal.
                if (ch == '{' || ch == '}') { f.Text.Append(ch); f.Curly += ch == '}' ? -1 : 1; pos++; continue; } // Braces likewise (director `{key}` runs as a separate pass).
                if (ch == '=')
                {
                    // `=`: everything so far is the kwarg name. A pending nested
                    // result becomes the name text; the name is trimmed for
                    // lookup but kept verbatim for the echo.
                    if (f.Pending is string per2 && per2 != "") f.Text = new StringBuilder(per2);
                    else if (f.Pending is not null && f.Pending.ToString() != "") f.Text = new StringBuilder(f.Pending.ToString()!);
                    string kwname = f.Text.ToString().Trim();
                    f.Kwargs[kwname] = "";
                    f.Echo.Append(f.Text.ToString()).Append(ch);
                    f.Text.Clear(); f.CurrentKwarg = kwname; pos++; continue;
                }
                if (ch == ',' || ch == ')')
                {
                    // `,` or a call-level `)`: the pending nested result or the
                    // accumulated text becomes the next arg/kwarg value.
                    // Inside inner parens/brackets the separator is literal text.
                    if (f.Paren > 1) { f.Text.Append(ch); if (ch == ')') f.Paren--; pos++; continue; }
                    if (f.Square > 0 || f.Curly > 0) { f.Text.Append(ch); pos++; continue; }
                    FinalizeArg(f, ch);
                    if (ch == ')')
                    {
                        // `)`: consume it, run the call (blanked in strip mode,
                        // escaped in escape mode), and settle the result: nested
                        // frames hand the raw value to the parent; top-level
                        // frames append it to the output, or stash it as pending
                        // when no literal text precedes it.
                        f.Paren = 0;
                        pos++;
                        object? exec = stripMode ? (object?)"" : escapeMode ? (object?)(escapeChar + f.Echo.ToString()) : ExecuteCall(callables, defaultKwargs, owner, ToParsedFunc(f), raiseErrors, reservedKwargs);
                        if (depth > 1) return (true, exec, "");
                        if (sawTopLiteral) outTop.Append(exec?.ToString() ?? "");
                        else topPending = exec;
                        return (true, null, "");
                    }
                    pos++; continue;
                }
                f.Text.Append(ch); pos++; // Ordinary char.
            }
            // End of input with the frame still open: echo the raw source.
            return (false, null, f.Echo.ToString() + f.Text.ToString() + (f.Pending?.ToString() ?? ""));
        }

        // Folds a pending nested result into the text buffer.
        static void FlushPending(Frame f)
        {
            if (f.Pending is string ers && ers != "") { f.Text.Append(ers); f.Pending = null; }
            else if (f.Pending is not null && f.Pending.ToString() != "") { f.Text.Append(f.Pending.ToString()!); f.Pending = null; }
        }

        // `,` or a call-level `)`: the pending nested result or the
        // accumulated text becomes the next arg/kwarg value. A pending
        // nested result keeps its raw object for positional args;
        // everything else stringifies here. The echo records the executed
        // value plus the raw text, so an unclosed parent echoes faithfully.
        static void FinalizeArg(Frame f, char ch)
        {
            if (f.Pending is string per3 && per3 != "")
            {
                if (f.CurrentKwarg != "") f.Kwargs[f.CurrentKwarg] = per3; else f.Args.Add(per3);
            }
            else if (f.Pending is not null && f.Pending.ToString() != "")
            {
                var sE = f.Pending.ToString()!;
                if (f.CurrentKwarg != "") f.Kwargs[f.CurrentKwarg] = sE; else f.Args.Add(f.Pending);
            }
            else
            {
                if (!f.QuotedSeen) f.Text = new StringBuilder(f.Text.ToString().Trim());
                if (f.CurrentKwarg != "") f.Kwargs[f.CurrentKwarg] = f.Text.ToString();
                else if (f.QuotedSeen || f.Text.ToString().Trim().Length > 0) f.Args.Add(f.Text.ToString());
            }
            string execStr = f.Pending?.ToString() ?? "";
            if (!string.IsNullOrEmpty(execStr)) f.Echo.Append(execStr);
            f.Echo.Append(f.Text.ToString()).Append(ch);
            f.CurrentKwarg = ""; f.Pending = null; f.Text.Clear(); f.QuotedSeen = false;
        }

        ParsedFunc ToParsedFunc(Frame f)
        {
            var pf = new ParsedFunc { FuncName = f.Name };
            pf.Prefix = startChar;
            pf.Args.AddRange(f.Args);
            foreach (var kv in f.Kwargs) pf.Kwargs[kv.Key] = kv.Value;
            pf.FullStr.Append(f.Echo.ToString());
            return pf;
        }
    }
}
