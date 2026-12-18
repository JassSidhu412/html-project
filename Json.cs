// ============================================================================
//  Json.cs  -  single-file JSON serializer / deserializer
//  Target : .NET Framework 4.0+  (C# 5 compatible, no NuGet, no third party)
//
//  Quick usage
//      using FastJson;
//
//      string s   = Json.Serialize(obj);                       // pretty, 2 spaces
//      string s2  = Json.Serialize(obj, JsonIndent.None);      // one line
//      var opt    = new JsonOptions { Indent = JsonIndent.Tab, IgnoreNulls = true };
//      string s3  = Json.Serialize(obj, opt);
//
//      MyType t   = Json.Deserialize<MyType>(text);
//      dynamic d  = Json.DeserializeObject(text);              // no classes needed:
//      string n   = d.user.name;  long id = d.items[0].id;    //   objects -> JsonObject, arrays -> JsonArray,
//      int age    = d.Get<int>("user.age", 0);                 //   scalars -> string / long / double / bool / null
//      (the file that USES 'dynamic' must reference Microsoft.CSharp.dll: csc /r:Microsoft.CSharp.dll ...)
//      var dict   = Json.DeserializeDict(text);                // Dictionary<string,object>
//
//      Json.Save(obj, "config.json");
//      var cfg    = Json.LoadOrDefault<Config>("config.json"); // new Config() when file is missing
//
//  Attributes (on properties / fields)
//      [JsonProperty("name", Order = 1)]  rename / force-include non-public member / ordering
//      [JsonIgnore]                       skip member
//      [JsonRequired]                     must be present and non-null (read) / non-null (write)
//      [JsonInline]                       write this array/object on ONE line (also valid on a class)
//
//  Errors: JsonException carries Line, Column, Position and Path ("$.a.list[2].name").
// ============================================================================
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;

namespace FastJson
{
    // ------------------------------------------------------------------ attributes

    /// <summary>Renames a member in JSON, or includes a non-public member.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class JsonPropertyAttribute : Attribute
    {
        public string Name { get; private set; }
        /// <summary>Members are written by ascending Order (default 0), then declaration order.</summary>
        public int Order { get; set; }
        public JsonPropertyAttribute() { }
        public JsonPropertyAttribute(string name) { Name = name; }
    }

    /// <summary>Member is never serialized or deserialized.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class JsonIgnoreAttribute : Attribute { }

    /// <summary>Member must exist (and not be null) in the JSON when reading; must not be null when writing.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, AllowMultiple = false)]
    public sealed class JsonRequiredAttribute : Attribute { }

    /// <summary>Writes the array / object (and everything inside it) on a single line.</summary>
    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false)]
    public sealed class JsonInlineAttribute : Attribute { }

    // ------------------------------------------------------------------ options

    public enum JsonIndent { None, Tab, Spaces2, Spaces4 }

    public sealed class JsonOptions
    {
        /// <summary>None = everything on one line. Default: Spaces2.</summary>
        public JsonIndent Indent { get; set; }
        /// <summary>Do not write members whose value is null.</summary>
        public bool IgnoreNulls { get; set; }
        /// <summary>Enums as names (true, default) or numbers.</summary>
        public bool EnumAsString { get; set; }
        /// <summary>Match JSON keys to members ignoring case when reading. Default true.</summary>
        public bool CaseInsensitive { get; set; }
        /// <summary>Accept // and /* */ comments when reading. Default true.</summary>
        public bool AllowComments { get; set; }
        /// <summary>Accept [1,2,] and {"a":1,} when reading. Default true.</summary>
        public bool AllowTrailingCommas { get; set; }
        /// <summary>Maximum nesting depth (protects against stack overflow / circular references). Default 128.</summary>
        public int MaxDepth { get; set; }
        /// <summary>New line sequence used when indenting. Default Environment.NewLine.</summary>
        public string NewLine { get; set; }

        public JsonOptions()
        {
            Indent = JsonIndent.Spaces2;
            EnumAsString = true;
            CaseInsensitive = true;
            AllowComments = true;
            AllowTrailingCommas = true;
            MaxDepth = 128;
            NewLine = Environment.NewLine;
        }

        public JsonOptions Clone() { return (JsonOptions)MemberwiseClone(); }
    }

    // ------------------------------------------------------------------ exception

    public class JsonException : Exception
    {
        readonly string reason;
        /// <summary>1-based line (0 when not applicable, e.g. serialization).</summary>
        public int Line { get; private set; }
        /// <summary>1-based column (0 when not applicable).</summary>
        public int Column { get; private set; }
        /// <summary>0-based character offset in the input text.</summary>
        public int Position { get; private set; }
        /// <summary>JSON path such as $.items[3].name</summary>
        public string Path { get; private set; }
        /// <summary>Set by Json.Load when the error came from a file.</summary>
        public string FileName { get; set; }
        /// <summary>The message without location information.</summary>
        public string Reason { get { return reason; } }

        public JsonException(string reason, int line, int column, int position, string path, Exception inner)
            : base(reason, inner)
        {
            this.reason = reason; Line = line; Column = column; Position = position; Path = path;
        }

        public override string Message
        {
            get
            {
                var sb = new StringBuilder(reason);
                bool any = false;
                if (Line > 0) { sb.Append(" (line ").Append(Line).Append(", column ").Append(Column); any = true; }
                if (Path != null) { sb.Append(any ? ", path '" : " (path '").Append(Path).Append('\''); any = true; }
                if (any) sb.Append(')');
                if (FileName != null) sb.Append(" in file '").Append(FileName).Append('\'');
                return sb.ToString();
            }
        }
    }

    // ------------------------------------------------------------------ dynamic result types

    internal static class JsonPath
    {
        public static object Resolve(object cur, string path)
        {
            int i = 0;
            while (i < path.Length && cur != null)
            {
                char c = path[i];
                if (c == '.') { i++; continue; }
                if (c == '[')
                {
                    int e = path.IndexOf(']', i);
                    if (e < 0) return null;
                    string tok = path.Substring(i + 1, e - i - 1).Trim().Trim('"', '\'');
                    i = e + 1;
                    cur = Step(cur, tok);
                }
                else
                {
                    int e = i;
                    while (e < path.Length && path[e] != '.' && path[e] != '[') e++;
                    cur = Step(cur, path.Substring(i, e - i));
                    i = e;
                }
            }
            return cur;
        }

        static object Step(object cur, string tok)
        {
            JsonObject o = cur as JsonObject;
            if (o != null) return o[tok];
            JsonArray a = cur as JsonArray;
            int n;
            if (a != null && int.TryParse(tok, out n) && n >= 0 && n < a.Items.Count) return a.Items[n];
            return null;
        }

        public static T To<T>(object v, T fallback)
        {
            if (v == null) return fallback;
            if (v is T) return (T)v;
            try
            {
                Type t = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
                if (t.IsEnum) return (T)Enum.Parse(t, v.ToString(), true);
                return (T)Convert.ChangeType(v, t, CultureInfo.InvariantCulture);
            }
            catch (Exception) { return fallback; }
        }
    }

    /// <summary>
    /// Result of Json.DeserializeObject for a JSON object. Use as 'dynamic':  d.name.first, d["key with space"].
    /// Missing keys return null. Keys are matched exactly first, then ignoring case.
    /// Note: real members (Count, Keys, Has, Get, At) win over JSON keys with the same name - use d["Count"] for those.
    /// </summary>
    public sealed class JsonObject : DynamicObject, IEnumerable<KeyValuePair<string, object>>
    {
        internal readonly Dictionary<string, object> Dict;

        public JsonObject() { Dict = new Dictionary<string, object>(); }
        internal JsonObject(Dictionary<string, object> d) { Dict = d; }

        public int Count { get { return Dict.Count; } }
        public IEnumerable<string> Keys { get { return Dict.Keys; } }
        public bool Has(string name) { return Dict.ContainsKey(name); }

        public object this[string name]
        {
            get
            {
                object v;
                if (Dict.TryGetValue(name, out v)) return v;
                foreach (var kv in Dict)
                    if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
                return null;
            }
            set { Dict[name] = value; }
        }

        /// <summary>Safe deep lookup: At("items[0].owner.name"). Returns null if any step is missing.</summary>
        public object At(string path) { return JsonPath.Resolve(this, path); }
        public T Get<T>(string path) { return JsonPath.To<T>(JsonPath.Resolve(this, path), default(T)); }
        public T Get<T>(string path, T fallback) { return JsonPath.To<T>(JsonPath.Resolve(this, path), fallback); }

        public override bool TryGetMember(GetMemberBinder binder, out object result) { result = this[binder.Name]; return true; }
        public override bool TrySetMember(SetMemberBinder binder, object value) { Dict[binder.Name] = value; return true; }
        public override bool TryGetIndex(GetIndexBinder binder, object[] indexes, out object result)
        {
            string k = indexes.Length == 1 ? indexes[0] as string : null;
            if (k == null) { result = null; return false; }
            result = this[k]; return true;
        }
        public override bool TrySetIndex(SetIndexBinder binder, object[] indexes, object value)
        {
            string k = indexes.Length == 1 ? indexes[0] as string : null;
            if (k == null) return false;
            Dict[k] = value; return true;
        }
        public override IEnumerable<string> GetDynamicMemberNames() { return Dict.Keys; }

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() { return Dict.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() { return Dict.GetEnumerator(); }
        public override string ToString() { return Json.Serialize(this, JsonIndent.None); }
    }

    /// <summary>Result of Json.DeserializeObject for a JSON array. d.items[0], d.items.Count, foreach (var x in d.items).</summary>
    public sealed class JsonArray : DynamicObject, IEnumerable<object>
    {
        internal readonly List<object> Items;

        public JsonArray() { Items = new List<object>(); }
        internal JsonArray(List<object> l) { Items = l; }

        public int Count { get { return Items.Count; } }
        public int Length { get { return Items.Count; } }

        public object this[int index]
        {
            get { return index >= 0 && index < Items.Count ? Items[index] : null; }
            set { Items[index] = value; }
        }

        public void Add(object value) { Items.Add(value); }
        public object At(string path) { return JsonPath.Resolve(this, path); }
        public T Get<T>(string path) { return JsonPath.To<T>(JsonPath.Resolve(this, path), default(T)); }
        public T Get<T>(string path, T fallback) { return JsonPath.To<T>(JsonPath.Resolve(this, path), fallback); }

        public override bool TryGetIndex(GetIndexBinder binder, object[] indexes, out object result)
        {
            if (indexes.Length == 1 && indexes[0] is int) { result = this[(int)indexes[0]]; return true; }
            result = null; return false;
        }

        public IEnumerator<object> GetEnumerator() { return Items.GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() { return Items.GetEnumerator(); }
        public override string ToString() { return Json.Serialize(this, JsonIndent.None); }
    }

    // ------------------------------------------------------------------ main class

    public static class Json
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly ConcurrentDictionary<Type, TInfo> cache = new ConcurrentDictionary<Type, TInfo>();
        static readonly object BoxTrue = true, BoxFalse = false;
        static JsonOptions defaults = new JsonOptions();
        [ThreadStatic] static StringBuilder sbCache;

        /// <summary>Options used when none are passed.</summary>
        public static JsonOptions DefaultOptions
        {
            get { return defaults; }
            set { defaults = value ?? new JsonOptions(); }
        }

        // ---------------------------------------------------------- serialize

        public static string Serialize(object value) { return Serialize(value, (JsonOptions)null); }

        public static string Serialize(object value, JsonIndent indent)
        {
            var o = defaults.Clone(); o.Indent = indent; return Serialize(value, o);
        }

        public static string Serialize(object value, JsonIndent indent, bool ignoreNulls)
        {
            var o = defaults.Clone(); o.Indent = indent; o.IgnoreNulls = ignoreNulls; return Serialize(value, o);
        }

        public static string Serialize(object value, JsonOptions options)
        {
            if (options == null) options = defaults;
            StringBuilder sb = sbCache; sbCache = null;
            if (sb == null) sb = new StringBuilder(256); else sb.Length = 0;
            new Writer(sb, options).Write(value, false);
            string r = sb.ToString();
            if (sb.Capacity <= (1 << 20)) sbCache = sb;
            return r;
        }

        // ---------------------------------------------------------- deserialize

        public static T Deserialize<T>(string json) { return Deserialize<T>(json, null); }

        public static T Deserialize<T>(string json, JsonOptions options)
        {
            object v = Deserialize(json, typeof(T), options);
            return v == null ? default(T) : (T)v;
        }

        public static object Deserialize(string json, Type type) { return Deserialize(json, type, null); }

        public static object Deserialize(string json, Type type, JsonOptions options)
        {
            if (json == null) throw new ArgumentNullException("json");
            if (type == null) throw new ArgumentNullException("type");
            return new Reader(json, options ?? defaults).ReadRoot(GetInfo(type));
        }

        /// <summary>Parses anything into dynamic-friendly values: objects become JsonObject, arrays JsonArray,
        /// numbers long (or double), plus string / bool / null. Assign to 'dynamic' and just dot your way in.</summary>
        public static object DeserializeObject(string json) { return DeserializeObject(json, null); }
        public static object DeserializeObject(string json, JsonOptions options)
        {
            if (json == null) throw new ArgumentNullException("json");
            var r = new Reader(json, options ?? defaults);
            r.WrapDynamic = true;
            return r.ReadRoot(GetInfo(typeof(object)));
        }

        public static Dictionary<string, object> DeserializeDict(string json)
        {
            return (Dictionary<string, object>)Deserialize(json, typeof(Dictionary<string, object>), null);
        }

        public static Dictionary<string, object> DeserializeDict(string json, JsonOptions options)
        {
            return (Dictionary<string, object>)Deserialize(json, typeof(Dictionary<string, object>), options);
        }

        public static Dictionary<string, T> DeserializeDict<T>(string json)
        {
            return (Dictionary<string, T>)Deserialize(json, typeof(Dictionary<string, T>), null);
        }

        public static bool TryDeserialize<T>(string json, out T result, out JsonException error)
        {
            try { result = Deserialize<T>(json); error = null; return true; }
            catch (JsonException ex) { result = default(T); error = ex; return false; }
        }

        // ---------------------------------------------------------- files

        /// <summary>Writes UTF-8 (no BOM). Writes a temp file first so a crash cannot leave a half-written file.</summary>
        public static void Save(object value, string path) { Save(value, path, null); }

        public static void Save(object value, string path, JsonOptions options)
        {
            if (path == null) throw new ArgumentNullException("path");
            string text = Serialize(value, options);
            string dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        public static T Load<T>(string path) { return Load<T>(path, null); }

        public static T Load<T>(string path, JsonOptions options)
        {
            if (path == null) throw new ArgumentNullException("path");
            string text = File.ReadAllText(path, Encoding.UTF8);
            try { return Deserialize<T>(text, options); }
            catch (JsonException ex) { ex.FileName = path; throw; }
        }

        /// <summary>Returns a new T() when the file does not exist (handy for config.json).</summary>
        public static T LoadOrDefault<T>(string path) where T : new() { return LoadOrDefault<T>(path, null); }

        public static T LoadOrDefault<T>(string path, JsonOptions options) where T : new()
        {
            return File.Exists(path) ? Load<T>(path, options) : new T();
        }

        // ================================================================== internals

        static TInfo GetInfo(Type t)
        {
            TInfo ti;
            if (cache.TryGetValue(t, out ti)) return ti;
            return cache.GetOrAdd(t, new TInfo(t));
        }

        static string TypeName(Type t)
        {
            if (t.IsArray) return TypeName(t.GetElementType()) + "[]";
            if (!t.IsGenericType) return t.Name;
            string n = t.Name; int i = n.IndexOf('`'); if (i > 0) n = n.Substring(0, i);
            var a = t.GetGenericArguments();
            var sb = new StringBuilder(n).Append('<');
            for (int k = 0; k < a.Length; k++) { if (k > 0) sb.Append(", "); sb.Append(TypeName(a[k])); }
            return sb.Append('>').ToString();
        }

        static Type FindGeneric(Type t, Type def)
        {
            if (t.IsGenericType && t.GetGenericTypeDefinition() == def) return t;
            foreach (Type i in t.GetInterfaces())
                if (i.IsGenericType && i.GetGenericTypeDefinition() == def) return i;
            return null;
        }

        static void AppendEscaped(StringBuilder sb, string s)
        {
            sb.Append('"');
            int start = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= ' ' && c != '"' && c != '\\' && c != '\u2028' && c != '\u2029') continue;
                if (i > start) sb.Append(s, start, i - start);
                start = i + 1;
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default: sb.Append("\\u").Append(((int)c).ToString("x4")); break;
                }
            }
            if (start < s.Length) sb.Append(s, start, s.Length - start);
            sb.Append('"');
        }

        enum K
        {
            Dynamic, String, Bool, Number, Char, Enum, DateTime, DateTimeOffset, TimeSpan, Guid, Uri, Bytes,
            Nullable, Array, List, Dict, Class
        }

        // ------------------------------------------------------------------ path tracking

        sealed class PathTracker
        {
            string[] keys = new string[16];
            int[] idx = new int[16];
            int d;
            public int Depth { get { return d; } }

            void Grow()
            {
                Array.Resize(ref keys, keys.Length * 2);
                Array.Resize(ref idx, idx.Length * 2);
            }
            public void Push(string key) { if (d == keys.Length) Grow(); keys[d] = key; d++; }
            public void Push(int index) { if (d == keys.Length) Grow(); keys[d] = null; idx[d] = index; d++; }
            public void Pop() { d--; }

            static bool Simple(string s)
            {
                if (s.Length == 0) return false;
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    if (!(c == '_' || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))) return false;
                }
                return true;
            }

            public override string ToString()
            {
                var sb = new StringBuilder("$");
                for (int i = 0; i < d; i++)
                {
                    if (keys[i] == null) sb.Append('[').Append(idx[i]).Append(']');
                    else if (Simple(keys[i])) sb.Append('.').Append(keys[i]);
                    else sb.Append("[\"").Append(keys[i]).Append("\"]");
                }
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------------ type metadata

        sealed class Member
        {
            public string Name, KeyJson;
            public Type Type;
            public Func<object, object> Get;
            public Action<object, object> Set;
            public bool Inline, Required;
            public int Order, Seq, Index, Token;
            TInfo info;
            public TInfo Info { get { return info ?? (info = GetInfo(Type)); } }
        }

        sealed class TInfo
        {
            public readonly Type Type;
            public K Kind;
            public TypeCode Code;
            public bool Inline, CanBeNull;
            public Type ElemType, KeyType, EnumUnderlying;
            public string FactoryError;
            public readonly ConcurrentDictionary<object, string> EnumNames = new ConcurrentDictionary<object, string>();

            TInfo inner;
            Func<object> factory;
            bool factoryInit;
            MethodInfo addMethod;
            bool addInit;
            volatile Member[] members;
            Dictionary<string, Member> map, mapCI;
            public int RequiredCount;

            public TInfo Inner { get { return inner ?? (inner = GetInfo(ElemType)); } }

            public TInfo(Type t)
            {
                Type = t;
                Inline = Attribute.IsDefined(t, typeof(JsonInlineAttribute), false);
                Type u = Nullable.GetUnderlyingType(t);
                CanBeNull = !t.IsValueType || u != null;

                if (t == typeof(object)) Kind = K.Dynamic;
                else if (u != null) { Kind = K.Nullable; ElemType = u; }
                else if (t.IsEnum) { Kind = K.Enum; EnumUnderlying = Enum.GetUnderlyingType(t); }
                else
                {
                    Code = System.Type.GetTypeCode(t);
                    switch (Code)
                    {
                        case TypeCode.Boolean: Kind = K.Bool; break;
                        case TypeCode.String: Kind = K.String; break;
                        case TypeCode.Char: Kind = K.Char; break;
                        case TypeCode.DateTime: Kind = K.DateTime; break;
                        case TypeCode.Object: ClassifyComplex(t); break;
                        case TypeCode.DBNull:
                        case TypeCode.Empty: Kind = K.Class; break;
                        default: Kind = K.Number; break;
                    }
                }
            }

            void ClassifyComplex(Type t)
            {
                if (t == typeof(DateTimeOffset)) Kind = K.DateTimeOffset;
                else if (t == typeof(TimeSpan)) Kind = K.TimeSpan;
                else if (t == typeof(Guid)) Kind = K.Guid;
                else if (t == typeof(Uri)) Kind = K.Uri;
                else if (t == typeof(byte[])) Kind = K.Bytes;
                else if (t.IsArray && t.GetArrayRank() == 1) { Kind = K.Array; ElemType = t.GetElementType(); }
                else
                {
                    Type gd = FindGeneric(t, typeof(IDictionary<,>));
                    if (gd != null || typeof(IDictionary).IsAssignableFrom(t))
                    {
                        Kind = K.Dict;
                        if (gd != null) { var a = gd.GetGenericArguments(); KeyType = a[0]; ElemType = a[1]; }
                        else { KeyType = typeof(string); ElemType = typeof(object); }
                    }
                    else if (typeof(IEnumerable).IsAssignableFrom(t))
                    {
                        Kind = K.List;
                        Type ge = FindGeneric(t, typeof(IEnumerable<>));
                        ElemType = ge != null ? ge.GetGenericArguments()[0] : typeof(object);
                    }
                    else Kind = K.Class;
                }
            }

            // ---- instance creation
            public Func<object> GetFactory()
            {
                if (!factoryInit)
                {
                    lock (this)
                    {
                        if (!factoryInit) { factory = BuildFactory(); factoryInit = true; }
                    }
                }
                return factory;
            }

            Func<object> BuildFactory()
            {
                Type conc = Type;
                if (Kind == K.Array) conc = typeof(List<>).MakeGenericType(ElemType);
                else if (Kind == K.List && (Type.IsInterface || Type.IsAbstract))
                {
                    Type c = (Type.IsGenericType && Type.GetGenericTypeDefinition() == typeof(ISet<>))
                        ? typeof(HashSet<>).MakeGenericType(ElemType)
                        : typeof(List<>).MakeGenericType(ElemType);
                    if (!Type.IsAssignableFrom(c)) { FactoryError = "Cannot deserialize into collection type " + TypeName(Type); return null; }
                    conc = c;
                }
                else if (Kind == K.Dict && (Type.IsInterface || Type.IsAbstract))
                {
                    Type c = typeof(Dictionary<,>).MakeGenericType(KeyType, ElemType);
                    if (!Type.IsAssignableFrom(c)) { FactoryError = "Cannot deserialize into dictionary type " + TypeName(Type); return null; }
                    conc = c;
                }

                if (conc.IsAbstract || conc.IsInterface)
                {
                    FactoryError = "Cannot create an instance of abstract type or interface " + TypeName(conc);
                    return null;
                }
                try
                {
                    if (conc.IsValueType)
                        return Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(conc), typeof(object))).Compile();
                    ConstructorInfo pub = conc.GetConstructor(BindingFlags.Instance | BindingFlags.Public, null, System.Type.EmptyTypes, null);
                    if (pub != null)
                        return Expression.Lambda<Func<object>>(Expression.Convert(Expression.New(pub), typeof(object))).Compile();
                }
                catch (Exception) { }
                ConstructorInfo priv = conc.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, System.Type.EmptyTypes, null);
                if (priv != null) return delegate { return priv.Invoke(null); };
                FactoryError = TypeName(conc) + " has no parameterless constructor";
                return null;
            }

            public MethodInfo GetAddMethod()
            {
                if (!addInit)
                {
                    addMethod = Type.GetMethod("Add", new Type[] { ElemType });
                    addInit = true;
                }
                return addMethod;
            }

            public string EnumName(object v)
            {
                string s;
                if (EnumNames.TryGetValue(v, out s)) return s;
                s = v.ToString();
                EnumNames[v] = s;
                return s;
            }

            // ---- members
            public Member[] GetMembers()
            {
                Member[] m = members;
                if (m != null) return m;
                lock (this)
                {
                    if (members == null) Build();
                    return members;
                }
            }

            public Member Find(string key, bool ignoreCase)
            {
                GetMembers();
                Member m;
                if (map.TryGetValue(key, out m)) return m;
                if (ignoreCase && mapCI.TryGetValue(key, out m)) return m;
                return null;
            }

            void Build()
            {
                var levels = new List<List<Member>>();
                var seen = new HashSet<string>();
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                for (Type t = Type; t != null && t != typeof(object) && t != typeof(ValueType); t = t.BaseType)
                {
                    var lv = new List<Member>();
                    foreach (PropertyInfo pi in t.GetProperties(F))
                    {
                        if (pi.GetIndexParameters().Length > 0) continue;
                        if (!seen.Add(pi.Name)) continue;
                        Member m = MakeMember(pi);
                        if (m != null) lv.Add(m);
                    }
                    foreach (FieldInfo fi in t.GetFields(F))
                    {
                        if (!seen.Add(fi.Name)) continue;
                        Member m = MakeMember(fi);
                        if (m != null) lv.Add(m);
                    }
                    lv.Sort(delegate (Member a, Member b) { return a.Token.CompareTo(b.Token); });
                    levels.Insert(0, lv);
                }

                var all = new List<Member>();
                foreach (var lv in levels) all.AddRange(lv);
                for (int i = 0; i < all.Count; i++) all[i].Seq = i;
                bool ordered = false;
                foreach (Member m in all) if (m.Order != 0) { ordered = true; break; }
                if (ordered)
                    all.Sort(delegate (Member a, Member b) { return a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Seq.CompareTo(b.Seq); });

                var mp = new Dictionary<string, Member>(StringComparer.Ordinal);
                var mpci = new Dictionary<string, Member>(StringComparer.OrdinalIgnoreCase);
                int req = 0;
                for (int i = 0; i < all.Count; i++)
                {
                    Member m = all[i];
                    m.Index = i;
                    mp[m.Name] = m;
                    if (!mpci.ContainsKey(m.Name)) mpci[m.Name] = m;
                    if (m.Required && m.Set != null) req++;
                }
                map = mp; mapCI = mpci; RequiredCount = req;
                members = all.ToArray();
            }

            static Member MakeMember(MemberInfo mi)
            {
                if (Attribute.IsDefined(mi, typeof(JsonIgnoreAttribute))) return null;
                var pa = (JsonPropertyAttribute)Attribute.GetCustomAttribute(mi, typeof(JsonPropertyAttribute));
                bool explicitly = pa != null;
                PropertyInfo pi = mi as PropertyInfo;
                FieldInfo fi = mi as FieldInfo;
                Type mt; bool canSet;
                if (pi != null)
                {
                    MethodInfo g = pi.GetGetMethod(true);
                    if (g == null || g.IsStatic) return null;
                    if (!g.IsPublic && !explicitly) return null;
                    MethodInfo st = pi.GetSetMethod(true);
                    canSet = st != null && (st.IsPublic || explicitly);
                    mt = pi.PropertyType;
                }
                else
                {
                    if (fi.IsStatic || fi.IsNotSerialized) return null;
                    if (Attribute.IsDefined(fi, typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute))) return null;
                    if (!fi.IsPublic && !explicitly) return null;
                    mt = fi.FieldType; canSet = true;
                }
                if (mt.IsPointer) return null;

                var m = new Member();
                m.Name = (pa != null && !string.IsNullOrEmpty(pa.Name)) ? pa.Name : mi.Name;
                m.Order = pa != null ? pa.Order : 0;
                m.Type = mt;
                m.Token = mi.MetadataToken;
                m.Inline = Attribute.IsDefined(mi, typeof(JsonInlineAttribute));
                m.Required = Attribute.IsDefined(mi, typeof(JsonRequiredAttribute));
                var kb = new StringBuilder(); AppendEscaped(kb, m.Name); m.KeyJson = kb.ToString();
                MakeAccessors(mi, pi, fi, mt, canSet, m);
                return m;
            }

            static void MakeAccessors(MemberInfo mi, PropertyInfo pi, FieldInfo fi, Type mt, bool canSet, Member m)
            {
                Type decl = mi.DeclaringType;
                try
                {
                    ParameterExpression po = Expression.Parameter(typeof(object), "o");
                    Expression inst = Expression.Convert(po, decl);
                    Expression acc = pi != null ? Expression.Property(inst, pi) : Expression.Field(inst, fi);
                    m.Get = Expression.Lambda<Func<object, object>>(Expression.Convert(acc, typeof(object)), po).Compile();
                }
                catch (Exception)
                {
                    if (pi != null) m.Get = delegate (object x) { return pi.GetValue(x, null); };
                    else m.Get = delegate (object x) { return fi.GetValue(x); };
                }

                if (!canSet) return;
                bool readOnlyField = fi != null && fi.IsInitOnly;
                if (!decl.IsValueType && !readOnlyField)
                {
                    try
                    {
                        ParameterExpression so = Expression.Parameter(typeof(object), "o");
                        ParameterExpression sv = Expression.Parameter(typeof(object), "v");
                        Expression inst = Expression.Convert(so, decl);
                        Expression acc = pi != null ? Expression.Property(inst, pi) : Expression.Field(inst, fi);
                        m.Set = Expression.Lambda<Action<object, object>>(Expression.Assign(acc, Expression.Convert(sv, mt)), so, sv).Compile();
                        return;
                    }
                    catch (Exception) { }
                }
                if (pi != null) m.Set = delegate (object x, object v) { pi.SetValue(x, v, null); };
                else m.Set = delegate (object x, object v) { fi.SetValue(x, v); };
            }
        }

        // ================================================================== WRITER

        sealed class Writer
        {
            readonly StringBuilder sb;
            readonly JsonOptions o;
            readonly bool compact;
            readonly string unit, nl;
            readonly PathTracker path = new PathTracker();
            readonly char[] num = new char[20];
            int level;
            bool inlineMode;

            public Writer(StringBuilder sb, JsonOptions o)
            {
                this.sb = sb; this.o = o;
                compact = o.Indent == JsonIndent.None;
                switch (o.Indent)
                {
                    case JsonIndent.Tab: unit = "\t"; break;
                    case JsonIndent.Spaces2: unit = "  "; break;
                    case JsonIndent.Spaces4: unit = "    "; break;
                }
                nl = o.NewLine ?? "\n";
            }

            JsonException Err(string msg) { return new JsonException(msg, 0, 0, 0, path.ToString(), null); }

            void Push(string k)
            {
                if (path.Depth >= o.MaxDepth) throw Err("Maximum depth of " + o.MaxDepth + " exceeded (circular reference?)");
                path.Push(k);
            }
            void Push(int i)
            {
                if (path.Depth >= o.MaxDepth) throw Err("Maximum depth of " + o.MaxDepth + " exceeded (circular reference?)");
                path.Push(i);
            }

            bool Pretty { get { return !compact && !inlineMode; } }

            void NewLine()
            {
                sb.Append(nl);
                for (int i = 0; i < level; i++) sb.Append(unit);
            }

            bool Begin(char open, bool wantInline)
            {
                sb.Append(open);
                level++;
                if (wantInline && !compact && !inlineMode) { inlineMode = true; return true; }
                return false;
            }

            void End(char close, bool hadItems, bool entered)
            {
                level--;
                if (hadItems && Pretty) NewLine();
                sb.Append(close);
                if (entered) inlineMode = false;
            }

            void Item(bool first)
            {
                if (!first) sb.Append(',');
                if (Pretty) NewLine();
            }

            void Colon()
            {
                sb.Append(':');
                if (Pretty) sb.Append(' ');
            }

            public void Write(object v, bool inlineHint)
            {
                if (v == null) { sb.Append("null"); return; }
                JsonObject jo = v as JsonObject;
                if (jo != null) { WriteDict(jo.Dict, inlineHint); return; }
                JsonArray ja = v as JsonArray;
                if (ja != null) { WriteList(ja.Items, inlineHint); return; }
                TInfo ti = GetInfo(v.GetType());
                switch (ti.Kind)
                {
                    case K.String: AppendEscaped(sb, (string)v); break;
                    case K.Bool: sb.Append((bool)v ? "true" : "false"); break;
                    case K.Number: WriteNumber(v, ti.Code); break;
                    case K.Char: AppendEscaped(sb, new string((char)v, 1)); break;
                    case K.Enum: WriteEnum(v, ti); break;
                    case K.DateTime: AppendEscaped(sb, ((DateTime)v).ToString("o", Inv)); break;
                    case K.DateTimeOffset: AppendEscaped(sb, ((DateTimeOffset)v).ToString("o", Inv)); break;
                    case K.TimeSpan: AppendEscaped(sb, ((TimeSpan)v).ToString("c", Inv)); break;
                    case K.Guid: AppendEscaped(sb, ((Guid)v).ToString()); break;
                    case K.Uri: AppendEscaped(sb, ((Uri)v).OriginalString); break;
                    case K.Bytes: AppendEscaped(sb, Convert.ToBase64String((byte[])v)); break;
                    case K.Array:
                    case K.List: WriteList(v, inlineHint || ti.Inline); break;
                    case K.Dict: WriteDict(v, inlineHint || ti.Inline); break;
                    case K.Class: WriteClass(ti, v, inlineHint || ti.Inline); break;
                    default: sb.Append("{}"); break;
                }
            }

            void AppendULong(ulong v)
            {
                if (v < 10) { sb.Append((char)('0' + (int)v)); return; }
                int i = 20;
                do { num[--i] = (char)('0' + (int)(v % 10)); v /= 10; } while (v != 0);
                sb.Append(num, i, 20 - i);
            }

            void AppendLong(long v)
            {
                if (v < 0)
                {
                    if (v == long.MinValue) { sb.Append("-9223372036854775808"); return; }
                    sb.Append('-'); v = -v;
                }
                AppendULong((ulong)v);
            }

            void WriteNumber(object v, TypeCode code)
            {
                switch (code)
                {
                    case TypeCode.Int32: AppendLong((int)v); break;
                    case TypeCode.Int64: AppendLong((long)v); break;
                    case TypeCode.Int16: AppendLong((short)v); break;
                    case TypeCode.SByte: AppendLong((sbyte)v); break;
                    case TypeCode.Byte: AppendULong((byte)v); break;
                    case TypeCode.UInt16: AppendULong((ushort)v); break;
                    case TypeCode.UInt32: AppendULong((uint)v); break;
                    case TypeCode.UInt64: AppendULong((ulong)v); break;
                    case TypeCode.Double:
                        {
                            double d = (double)v;
                            if (double.IsNaN(d) || double.IsInfinity(d)) throw Err("Cannot write " + d.ToString(Inv) + " as JSON number");
                            sb.Append(d.ToString("R", Inv));
                            break;
                        }
                    case TypeCode.Single:
                        {
                            float f = (float)v;
                            if (float.IsNaN(f) || float.IsInfinity(f)) throw Err("Cannot write " + f.ToString(Inv) + " as JSON number");
                            sb.Append(f.ToString("R", Inv));
                            break;
                        }
                    case TypeCode.Decimal: sb.Append(((decimal)v).ToString(Inv)); break;
                    default: throw Err("Unsupported number type " + code);
                }
            }

            void WriteEnum(object v, TInfo ti)
            {
                if (o.EnumAsString) { AppendEscaped(sb, ti.EnumName(v)); return; }
                WriteNumber(Convert.ChangeType(v, ti.EnumUnderlying, Inv), Type.GetTypeCode(ti.EnumUnderlying));
            }

            void WriteList(object v, bool inl)
            {
                bool entered = Begin('[', inl);
                int i = 0;
                IList list = v as IList;
                if (list != null)
                {
                    int cnt = list.Count;
                    for (; i < cnt; i++)
                    {
                        Item(i == 0); Push(i); Write(list[i], false); path.Pop();
                    }
                }
                else
                {
                    foreach (object item in (IEnumerable)v)
                    {
                        Item(i == 0); Push(i); Write(item, false); path.Pop(); i++;
                    }
                }
                End(']', i > 0, entered);
            }

            string KeyString(object k)
            {
                if (k == null) throw Err("Dictionary key is null");
                string s = k as string;
                if (s != null) return s;
                if (k is Enum) return GetInfo(k.GetType()).EnumName(k);
                IFormattable f = k as IFormattable;
                return f != null ? f.ToString(null, Inv) : k.ToString();
            }

            void WriteDict(object v, bool inl)
            {
                IDictionary d = v as IDictionary;
                if (d == null) throw Err("Unsupported dictionary type " + TypeName(v.GetType()));
                bool entered = Begin('{', inl);
                int i = 0;
                foreach (DictionaryEntry e in d)
                {
                    string key = KeyString(e.Key);
                    Item(i == 0);
                    AppendEscaped(sb, key); Colon();
                    Push(key); Write(e.Value, false); path.Pop();
                    i++;
                }
                End('}', i > 0, entered);
            }

            void WriteClass(TInfo ti, object v, bool inl)
            {
                Member[] ms = ti.GetMembers();
                bool entered = Begin('{', inl);
                int count = 0;
                for (int i = 0; i < ms.Length; i++)
                {
                    Member m = ms[i];
                    object mv = m.Get(v);
                    if (mv == null)
                    {
                        if (m.Required) { Push(m.Name); throw Err("Required property '" + m.Name + "' is null"); }
                        if (o.IgnoreNulls) continue;
                    }
                    Item(count == 0);
                    sb.Append(m.KeyJson); Colon();
                    Push(m.Name); Write(mv, m.Inline); path.Pop();
                    count++;
                }
                End('}', count > 0, entered);
            }
        }

        // ================================================================== READER

        sealed class Reader
        {
            readonly string s;
            readonly int n;
            int p;
            readonly JsonOptions o;
            readonly PathTracker path = new PathTracker();
            public bool WrapDynamic;

            public Reader(string s, JsonOptions o) { this.s = s; n = s.Length; this.o = o; }

            // ---- errors
            JsonException Err(string msg) { return Err(msg, p, null); }
            JsonException Err(string msg, int pos) { return Err(msg, pos, null); }
            JsonException Err(string msg, int pos, Exception inner)
            {
                if (pos > n) pos = n;
                if (pos < 0) pos = 0;
                int line = 1, last = -1;
                for (int i = 0; i < pos; i++) if (s[i] == '\n') { line++; last = i; }
                return new JsonException(msg, line, pos - last, pos, path.ToString(), inner);
            }

            static string KindName(char c)
            {
                if (c == '{') return "object";
                if (c == '[') return "array";
                if (c == '"') return "string";
                if (c == '-' || (c >= '0' && c <= '9')) return "number";
                if (c == 't' || c == 'f') return "boolean";
                if (c == 'n') return "null";
                return null;
            }

            string Found()
            {
                return p >= n ? "end of input" : "'" + s[p] + "'";
            }

            JsonException Mismatch(TInfo ti)
            {
                if (p >= n) return Err("Unexpected end of input");
                string k = KindName(s[p]);
                if (k == null) return Err("Unexpected character '" + s[p] + "'");
                return Err("Cannot convert JSON " + k + " to type " + TypeName(ti.Type));
            }

            void Push(string k)
            {
                if (path.Depth >= o.MaxDepth) throw Err("Maximum depth of " + o.MaxDepth + " exceeded");
                path.Push(k);
            }
            void Push(int i)
            {
                if (path.Depth >= o.MaxDepth) throw Err("Maximum depth of " + o.MaxDepth + " exceeded");
                path.Push(i);
            }

            // ---- root
            public object ReadRoot(TInfo ti)
            {
                if (n > 0 && s[0] == '\uFEFF') p = 1;
                Ws();
                if (p >= n) throw Err("Unexpected end of input: no JSON value found");
                object v = Read(ti);
                Ws();
                if (p < n) throw Err("Unexpected content after the end of the JSON value: " + Found());
                return v;
            }

            // ---- whitespace / comments
            void Ws()
            {
                for (; ; )
                {
                    while (p < n)
                    {
                        char c = s[p];
                        if (c == ' ' || c == '\n' || c == '\r' || c == '\t') p++; else break;
                    }
                    if (p + 1 < n && s[p] == '/' && o.AllowComments)
                    {
                        if (s[p + 1] == '/')
                        {
                            p += 2;
                            while (p < n && s[p] != '\n') p++;
                            continue;
                        }
                        if (s[p + 1] == '*')
                        {
                            int start = p;
                            int e = s.IndexOf("*/", p + 2, StringComparison.Ordinal);
                            if (e < 0) throw Err("Unterminated comment", start);
                            p = e + 2;
                            continue;
                        }
                    }
                    break;
                }
            }

            void ReadLiteral(string lit)
            {
                int e = p + lit.Length;
                if (e <= n && string.CompareOrdinal(s, p, lit, 0, lit.Length) == 0 && (e == n || !char.IsLetterOrDigit(s[e])))
                {
                    p = e; return;
                }
                throw Err("Invalid token; expected '" + lit + "'");
            }

            void ExpectColon()
            {
                Ws();
                if (p >= n || s[p] != ':') throw Err("Expected ':' after property name but found " + Found());
                p++;
            }

            // returns true when another member follows (p at its opening quote); false when '}' was consumed
            bool MoreMembers(bool first, int openPos)
            {
                Ws();
                if (p >= n) throw Err("Unterminated object; expected property name or '}'", openPos);
                char c = s[p];
                if (c == '}') { p++; return false; }
                if (!first)
                {
                    if (c != ',') throw Err("Expected ',' or '}' in object but found " + Found());
                    p++; Ws();
                    if (p >= n) throw Err("Unterminated object; expected property name or '}'", openPos);
                    if (s[p] == '}')
                    {
                        if (o.AllowTrailingCommas) { p++; return false; }
                        throw Err("Trailing comma is not allowed");
                    }
                }
                if (s[p] != '"') throw Err("Expected property name (string) but found " + Found());
                return true;
            }

            bool MoreItems(bool first, int openPos)
            {
                Ws();
                if (p >= n) throw Err("Unterminated array; expected value or ']'", openPos);
                char c = s[p];
                if (c == ']') { p++; return false; }
                if (!first)
                {
                    if (c != ',') throw Err("Expected ',' or ']' in array but found " + Found());
                    p++; Ws();
                    if (p >= n) throw Err("Unterminated array; expected value or ']'", openPos);
                    if (s[p] == ']')
                    {
                        if (o.AllowTrailingCommas) { p++; return false; }
                        throw Err("Trailing comma is not allowed");
                    }
                }
                return true;
            }

            // ---- strings
            string ReadString()
            {
                int start = ++p;
                for (int i = p; i < n; i++)
                {
                    char c = s[i];
                    if (c == '"') { p = i + 1; return s.Substring(start, i - start); }
                    if (c == '\\') return ReadStringSlow(start, i);
                    if (c < ' ') throw Err("Invalid control character in string (must be escaped)", i);
                }
                throw Err("Unterminated string", start - 1);
            }

            string ReadStringSlow(int start, int i)
            {
                var sb = new StringBuilder();
                sb.Append(s, start, i - start);
                p = i;
                while (p < n)
                {
                    char c = s[p];
                    if (c == '"') { p++; return sb.ToString(); }
                    if (c == '\\')
                    {
                        p++;
                        if (p >= n) break;
                        char e = s[p];
                        switch (e)
                        {
                            case '"': case '\\': case '/': sb.Append(e); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u': sb.Append((char)Hex4(p + 1)); p += 4; break;
                            default: throw Err("Invalid escape sequence '\\" + e + "'");
                        }
                        p++;
                    }
                    else if (c < ' ') throw Err("Invalid control character in string (must be escaped)");
                    else
                    {
                        int rs = p;
                        while (p < n && s[p] != '"' && s[p] != '\\' && s[p] >= ' ') p++;
                        sb.Append(s, rs, p - rs);
                    }
                }
                throw Err("Unterminated string", start - 1);
            }

            int Hex4(int at)
            {
                if (at + 4 > n) throw Err("Incomplete \\u escape sequence", at);
                int v = 0;
                for (int i = 0; i < 4; i++)
                {
                    char c = s[at + i]; int d;
                    if (c >= '0' && c <= '9') d = c - '0';
                    else if (c >= 'a' && c <= 'f') d = c - 'a' + 10;
                    else if (c >= 'A' && c <= 'F') d = c - 'A' + 10;
                    else throw Err("Invalid hex digit '" + c + "' in \\u escape", at + i);
                    v = (v << 4) | d;
                }
                return v;
            }

            // ---- numbers
            int ScanNumber(out bool isFloat)
            {
                int i = p; isFloat = false;
                if (s[i] == '-') i++;
                if (i >= n) throw Err("Invalid number: digit expected", i);
                if (s[i] == '0')
                {
                    i++;
                    if (i < n && s[i] >= '0' && s[i] <= '9') throw Err("Invalid number: leading zeros are not allowed", p);
                }
                else if (s[i] >= '1' && s[i] <= '9') { while (i < n && s[i] >= '0' && s[i] <= '9') i++; }
                else throw Err("Invalid number: digit expected but found '" + s[i] + "'", i);

                if (i < n && s[i] == '.')
                {
                    isFloat = true; i++;
                    int ds = i;
                    while (i < n && s[i] >= '0' && s[i] <= '9') i++;
                    if (i == ds) throw Err("Invalid number: digit expected after '.'", i);
                }
                if (i < n && (s[i] == 'e' || s[i] == 'E'))
                {
                    isFloat = true; i++;
                    if (i < n && (s[i] == '+' || s[i] == '-')) i++;
                    int ds = i;
                    while (i < n && s[i] >= '0' && s[i] <= '9') i++;
                    if (i == ds) throw Err("Invalid number: digit expected in exponent", i);
                }
                return i;
            }

            // null when out of range
            object ParseInteger(int start, int end, TypeCode code)
            {
                bool neg = s[start] == '-';
                ulong acc = 0;
                for (int i = neg ? start + 1 : start; i < end; i++)
                {
                    ulong d = (ulong)(s[i] - '0');
                    if (acc > (ulong.MaxValue - d) / 10) return null;
                    acc = acc * 10 + d;
                }
                switch (code)
                {
                    case TypeCode.Int32:
                        if (neg ? acc <= 2147483648UL : acc <= 2147483647UL) return (int)(neg ? -(long)acc : (long)acc);
                        return null;
                    case TypeCode.Int64:
                        if (neg) { if (acc <= 9223372036854775808UL) return acc == 9223372036854775808UL ? long.MinValue : -(long)acc; return null; }
                        if (acc <= (ulong)long.MaxValue) return (long)acc;
                        return null;
                    case TypeCode.Int16:
                        if (neg ? acc <= 32768UL : acc <= 32767UL) return (short)(neg ? -(long)acc : (long)acc);
                        return null;
                    case TypeCode.SByte:
                        if (neg ? acc <= 128UL : acc <= 127UL) return (sbyte)(neg ? -(long)acc : (long)acc);
                        return null;
                    case TypeCode.Byte: if ((!neg || acc == 0) && acc <= 255UL) return (byte)acc; return null;
                    case TypeCode.UInt16: if ((!neg || acc == 0) && acc <= 65535UL) return (ushort)acc; return null;
                    case TypeCode.UInt32: if ((!neg || acc == 0) && acc <= 4294967295UL) return (uint)acc; return null;
                    case TypeCode.UInt64: if (!neg || acc == 0) return acc; return null;
                }
                return null;
            }

            object ParseDouble(int start, int end, bool forceParse)
            {
                if (!forceParse && end - start <= 15)
                {
                    bool neg = s[start] == '-'; long a = 0;
                    for (int i = neg ? start + 1 : start; i < end; i++) a = a * 10 + (s[i] - '0');
                    return (double)(neg ? -a : a);
                }
                try
                {
                    double d = double.Parse(s.Substring(start, end - start), NumberStyles.Float, Inv);
                    if (double.IsInfinity(d)) throw new OverflowException();
                    return d;
                }
                catch (OverflowException ex) { throw Err("Number is out of range for Double", start, ex); }
            }

            object ReadNumber(TInfo ti)
            {
                int start = p; bool isFloat;
                int end = ScanNumber(out isFloat);
                object r;
                switch (ti.Code)
                {
                    case TypeCode.Double: r = ParseDouble(start, end, isFloat); break;
                    case TypeCode.Single:
                        try
                        {
                            float f = float.Parse(s.Substring(start, end - start), NumberStyles.Float, Inv);
                            if (float.IsInfinity(f)) throw new OverflowException();
                            r = f;
                        }
                        catch (OverflowException ex) { throw Err("Number is out of range for Single", start, ex); }
                        break;
                    case TypeCode.Decimal:
                        try { r = decimal.Parse(s.Substring(start, end - start), NumberStyles.Float, Inv); }
                        catch (OverflowException ex) { throw Err("Number is out of range for Decimal", start, ex); }
                        break;
                    default:
                        if (isFloat) throw Err("Cannot convert number '" + s.Substring(start, end - start) + "' to type " + TypeName(ti.Type), start);
                        r = ParseInteger(start, end, ti.Code);
                        if (r == null) throw Err("Number '" + s.Substring(start, end - start) + "' is out of range for type " + TypeName(ti.Type), start);
                        break;
                }
                p = end;
                return r;
            }

            object ReadNumberDynamic()
            {
                int start = p; bool f;
                int end = ScanNumber(out f);
                object r;
                if (!f)
                {
                    if (end - start <= 18)
                    {
                        bool neg = s[start] == '-'; long a = 0;
                        for (int i = neg ? start + 1 : start; i < end; i++) a = a * 10 + (s[i] - '0');
                        r = neg ? -a : a;
                    }
                    else
                    {
                        long l;
                        if (long.TryParse(s.Substring(start, end - start), NumberStyles.AllowLeadingSign, Inv, out l)) r = l;
                        else r = ParseDouble(start, end, true);
                    }
                }
                else r = ParseDouble(start, end, true);
                p = end;
                return r;
            }

            // ---- generic value
            object Read(TInfo ti)
            {
                Ws();
                if (p >= n) throw Err("Unexpected end of input; a value was expected");
                int start = p;
                char c = s[p];
                if (c == 'n')
                {
                    ReadLiteral("null");
                    if (!ti.CanBeNull) throw Err("Cannot convert null to type " + TypeName(ti.Type), start);
                    return null;
                }
                switch (ti.Kind)
                {
                    case K.Dynamic: return ReadDynamic();
                    case K.Nullable: return Read(ti.Inner);
                    case K.String:
                        if (c != '"') throw Mismatch(ti);
                        return ReadString();
                    case K.Bool:
                        if (c == 't') { ReadLiteral("true"); return BoxTrue; }
                        if (c == 'f') { ReadLiteral("false"); return BoxFalse; }
                        throw Mismatch(ti);
                    case K.Number:
                        if (c == '-' || (c >= '0' && c <= '9')) return ReadNumber(ti);
                        throw Mismatch(ti);
                    case K.Char:
                        {
                            if (c != '"') throw Mismatch(ti);
                            string cs = ReadString();
                            if (cs.Length != 1) throw Err("Expected a single character but found a string of length " + cs.Length, start);
                            return cs[0];
                        }
                    case K.Enum: return ReadEnum(ti, start);
                    case K.DateTime:
                    case K.DateTimeOffset:
                    case K.TimeSpan:
                    case K.Guid:
                    case K.Uri:
                    case K.Bytes: return ReadSpecial(ti, start);
                    case K.Array:
                    case K.List: return ReadList(ti);
                    case K.Dict: return ReadDict(ti);
                    default: return ReadClass(ti);
                }
            }

            object ReadEnum(TInfo ti, int start)
            {
                char c = s[p];
                if (c == '"')
                {
                    string str = ReadString();
                    try { return Enum.Parse(ti.Type, str, true); }
                    catch (Exception ex) { throw Err("'" + str + "' is not a valid value for enum " + TypeName(ti.Type), start, ex); }
                }
                if (c == '-' || (c >= '0' && c <= '9'))
                {
                    bool f; int end = ScanNumber(out f);
                    if (f) throw Err("Cannot convert a fractional number to enum " + TypeName(ti.Type), start);
                    object r = ParseInteger(start, end, TypeCode.Int64) ?? ParseInteger(start, end, TypeCode.UInt64);
                    if (r == null) throw Err("Number is out of range for enum " + TypeName(ti.Type), start);
                    p = end;
                    return Enum.ToObject(ti.Type, r);
                }
                throw Mismatch(ti);
            }

            object ReadSpecial(TInfo ti, int start)
            {
                if (s[p] != '"') throw Mismatch(ti);
                string str = ReadString();
                switch (ti.Kind)
                {
                    case K.DateTime:
                        { DateTime v; if (DateTime.TryParse(str, Inv, DateTimeStyles.RoundtripKind, out v)) return v; break; }
                    case K.DateTimeOffset:
                        { DateTimeOffset v; if (DateTimeOffset.TryParse(str, Inv, DateTimeStyles.RoundtripKind, out v)) return v; break; }
                    case K.TimeSpan:
                        { TimeSpan v; if (TimeSpan.TryParse(str, Inv, out v)) return v; break; }
                    case K.Guid:
                        { Guid v; if (Guid.TryParse(str, out v)) return v; break; }
                    case K.Uri:
                        { Uri v; if (Uri.TryCreate(str, UriKind.RelativeOrAbsolute, out v)) return v; break; }
                    case K.Bytes:
                        { try { return Convert.FromBase64String(str); } catch (FormatException) { } break; }
                }
                if (str.Length > 40) str = str.Substring(0, 40) + "...";
                throw Err("Invalid " + TypeName(ti.Type) + " value '" + str + "'", start);
            }

            // ---- arrays / lists
            object ReadList(TInfo ti)
            {
                if (s[p] != '[') throw Mismatch(ti);
                int start = p++;
                Func<object> fac = ti.GetFactory();
                if (fac == null) throw Err(ti.FactoryError, start);
                object coll = fac();
                IList il = coll as IList;
                MethodInfo add = null;
                if (il == null)
                {
                    add = ti.GetAddMethod();
                    if (add == null) throw Err("Collection type " + TypeName(ti.Type) + " has no Add method; cannot deserialize into it", start);
                }
                TInfo et = ti.Inner;
                bool first = true;
                int idx = 0;
                while (MoreItems(first, start))
                {
                    first = false;
                    Push(idx);
                    object item = Read(et);
                    path.Pop();
                    if (il != null) il.Add(item); else add.Invoke(coll, new object[] { item });
                    idx++;
                }
                if (ti.Kind == K.Array)
                {
                    Array arr = Array.CreateInstance(ti.ElemType, il.Count);
                    ((ICollection)il).CopyTo(arr, 0);
                    return arr;
                }
                return coll;
            }

            // ---- dictionaries
            object ConvertKey(string key, TInfo ti, int pos)
            {
                Type kt = ti.KeyType;
                if (kt == typeof(string) || kt == typeof(object)) return key;
                try
                {
                    if (kt.IsEnum) return Enum.Parse(kt, key, true);
                    if (kt == typeof(Guid)) return new Guid(key);
                    return Convert.ChangeType(key, kt, Inv);
                }
                catch (Exception ex) { throw Err("Invalid dictionary key '" + key + "' for key type " + TypeName(kt), pos, ex); }
            }

            object ReadDict(TInfo ti)
            {
                if (s[p] != '{') throw Mismatch(ti);
                int start = p++;
                Func<object> fac = ti.GetFactory();
                if (fac == null) throw Err(ti.FactoryError, start);
                IDictionary d = fac() as IDictionary;
                if (d == null) throw Err("Dictionary type " + TypeName(ti.Type) + " does not implement IDictionary", start);
                TInfo vi = ti.Inner;
                bool first = true;
                while (MoreMembers(first, start))
                {
                    first = false;
                    int kpos = p;
                    string key = ReadString();
                    ExpectColon();
                    object k = ConvertKey(key, ti, kpos);
                    Push(key);
                    object val = Read(vi);
                    path.Pop();
                    d[k] = val;
                }
                return d;
            }

            // ---- classes
            object ReadClass(TInfo ti)
            {
                if (s[p] != '{') throw Mismatch(ti);
                int start = p++;
                Func<object> fac = ti.GetFactory();
                if (fac == null) throw Err(ti.FactoryError, start);
                object obj = fac();
                Member[] ms = ti.GetMembers();
                bool[] seen = ti.RequiredCount > 0 ? new bool[ms.Length] : null;
                bool first = true;
                while (MoreMembers(first, start))
                {
                    first = false;
                    string key = ReadString();
                    ExpectColon();
                    Member m = ti.Find(key, o.CaseInsensitive);
                    if (m == null || m.Set == null) { Skip(0); continue; }
                    Push(key);
                    object v = Read(m.Info);
                    path.Pop();
                    if (seen != null && v != null) seen[m.Index] = true;
                    try { m.Set(obj, v); }
                    catch (Exception ex)
                    {
                        Push(key);
                        throw Err("Cannot set property '" + m.Name + "': " + ex.Message, p, ex);
                    }
                }
                if (seen != null)
                {
                    for (int i = 0; i < ms.Length; i++)
                        if (ms[i].Required && ms[i].Set != null && !seen[i])
                            throw Err("Required property '" + ms[i].Name + "' is missing or null", start);
                }
                return obj;
            }

            // ---- untyped
            object ReadDynamic()
            {
                Ws();
                if (p >= n) throw Err("Unexpected end of input; a value was expected");
                char c = s[p];
                switch (c)
                {
                    case '{':
                        {
                            int start = p++;
                            var d = new Dictionary<string, object>();
                            bool first = true;
                            while (MoreMembers(first, start))
                            {
                                first = false;
                                string k = ReadString();
                                ExpectColon();
                                Push(k);
                                d[k] = ReadDynamic();
                                path.Pop();
                            }
                            return WrapDynamic ? (object)new JsonObject(d) : d;
                        }
                    case '[':
                        {
                            int start = p++;
                            var l = new List<object>();
                            bool first = true;
                            while (MoreItems(first, start))
                            {
                                first = false;
                                Push(l.Count);
                                l.Add(ReadDynamic());
                                path.Pop();
                            }
                            return WrapDynamic ? (object)new JsonArray(l) : l;
                        }
                    case '"': return ReadString();
                    case 't': ReadLiteral("true"); return BoxTrue;
                    case 'f': ReadLiteral("false"); return BoxFalse;
                    case 'n': ReadLiteral("null"); return null;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ReadNumberDynamic();
                        throw Err("Unexpected character '" + c + "'");
                }
            }

            // validates and skips a value without building anything
            void Skip(int depth)
            {
                Ws();
                if (p >= n) throw Err("Unexpected end of input; a value was expected");
                if (depth > o.MaxDepth) throw Err("Maximum depth of " + o.MaxDepth + " exceeded");
                char c = s[p];
                switch (c)
                {
                    case '{':
                        {
                            int start = p++;
                            bool first = true;
                            while (MoreMembers(first, start))
                            {
                                first = false;
                                ReadString(); ExpectColon(); Skip(depth + 1);
                            }
                            return;
                        }
                    case '[':
                        {
                            int start = p++;
                            bool first = true;
                            while (MoreItems(first, start)) { first = false; Skip(depth + 1); }
                            return;
                        }
                    case '"':
                        {
                            int start = p++;
                            while (p < n)
                            {
                                char d = s[p];
                                if (d == '"') { p++; return; }
                                if (d == '\\') { p += 2; continue; }
                                if (d < ' ') throw Err("Invalid control character in string (must be escaped)");
                                p++;
                            }
                            throw Err("Unterminated string", start);
                        }
                    case 't': ReadLiteral("true"); return;
                    case 'f': ReadLiteral("false"); return;
                    case 'n': ReadLiteral("null"); return;
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) { bool f; p = ScanNumber(out f); return; }
                        throw Err("Unexpected character '" + c + "'");
                }
            }
        }
    }
}
