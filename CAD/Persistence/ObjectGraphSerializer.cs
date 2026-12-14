using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;

#pragma warning disable SYSLIB0050, SYSLIB0051 // SerializationInfo/ISerializable are used as a data contract only, no formatter is involved.

namespace CAD.Persistence
{
    /// <summary>Thrown when a project file cannot be written or read.</summary>
    public sealed class ProjectFileException : Exception
    {
        public ProjectFileException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// Binary serializer of an object graph, a replacement of BinaryFormatter (removed from .NET 9+).
    /// It keeps the BinaryFormatter contract of the existing classes: [Serializable] types are written field by field
    /// ([NonSerialized] and event fields are skipped), <see cref="ISerializable"/> types through GetObjectData and the
    /// (SerializationInfo, StreamingContext) constructor, and [OnSerializing]/[OnDeserialized]/<see cref="IDeserializationCallback"/>
    /// are invoked. Shared references and cycles are preserved.
    /// </summary>
    /// <remarks>
    /// Only types of the application assemblies marked [Serializable], primitives, enums, arrays and a fixed set of
    /// generic collections can be read: a file never instantiates an arbitrary type.
    /// </remarks>
    internal static class ObjectGraphSerializer
    {
        const string Magic = "GCAD-GRAPH";
        const int Version = 1;

        enum Tag : byte { Null, String, Primitive, Enum, Color, Reference, Struct, Object }
        enum TypeKind : byte { Named, Generic, Array }

        static readonly StreamingContext Context = new StreamingContext(StreamingContextStates.File);

        static readonly Type[] Primitives =
        {
            typeof(bool), typeof(char), typeof(sbyte), typeof(byte), typeof(short), typeof(ushort), typeof(int), typeof(uint),
            typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal), typeof(DateTime), typeof(TimeSpan), typeof(Guid)
        };

        static readonly HashSet<Type> Collections = new HashSet<Type>
        {
            typeof(List<>), typeof(Dictionary<,>), typeof(HashSet<>), typeof(SortedDictionary<,>), typeof(SortedList<,>),
            typeof(Collection<>), typeof(ObservableCollection<>)
        };

        /// <summary>Plain geometric value types of WPF and System.Drawing, stored field by field.</summary>
        static readonly HashSet<Type> ValueStructs = new HashSet<Type>
        {
            typeof(System.Windows.Point), typeof(System.Windows.Size), typeof(System.Windows.Rect), typeof(System.Windows.Vector),
            typeof(Point), typeof(PointF), typeof(Size), typeof(SizeF), typeof(Rectangle), typeof(RectangleF)
        };

        static readonly Assembly[] AppAssemblies = { typeof(ObjectGraphSerializer).Assembly, typeof(GeoBase.Utils.UnitPoint).Assembly };

        static readonly Dictionary<string, Assembly> KnownAssemblies = new[]
            {
                typeof(object).Assembly, typeof(HashSet<>).Assembly, typeof(ObservableCollection<>).Assembly, typeof(Color).Assembly,
                typeof(System.Drawing.FontStyle).Assembly
            }.Concat(ValueStructs.Select(t => t.Assembly)).Concat(AppAssemblies).Distinct().ToDictionary(a => a.GetName().Name, StringComparer.Ordinal);

        public static void Serialize(Stream stream, object root)
        {
            var writer = new Writer(stream);
            writer.WriteRoot(root);
        }

        public static object Deserialize(Stream stream)
        {
            var reader = new Reader(stream);
            return reader.ReadRoot();
        }

        static bool IsApp(Type type) => AppAssemblies.Contains(type.Assembly);
        static bool IsPrimitive(Type type) => Array.IndexOf(Primitives, type) >= 0;
        static bool IsKeyValuePair(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>);
        static bool IsCollection(Type type) => type.IsGenericType && Collections.Contains(type.GetGenericTypeDefinition());

        /// <summary>Type of a value that may be stored in the file (runtime type of an instance).</summary>
        static bool IsAllowed(Type type)
        {
            if (type.IsEnum) return KnownAssemblies.ContainsKey(type.Assembly.GetName().Name);
            if (type == typeof(string) || type == typeof(object) || type == typeof(Color) || IsPrimitive(type) || ValueStructs.Contains(type)) return true;
            if (type.IsArray) return type.IsSZArray && IsAllowedArgument(type.GetElementType());
            if (IsKeyValuePair(type) || IsCollection(type)) return type.GetGenericArguments().All(IsAllowedArgument);
            return IsApp(type) && type.IsSerializable && !typeof(Delegate).IsAssignableFrom(type) && !type.ContainsGenericParameters;
        }

        /// <summary>Declared type used as an element or generic argument: interfaces and abstract bases are checked per instance.</summary>
        static bool IsAllowedArgument(Type type) => type.IsInterface || type.IsAbstract || type == typeof(object) || IsAllowed(type);

        static readonly Dictionary<Type, (string Key, FieldInfo Field)[]> FieldCache = new Dictionary<Type, (string, FieldInfo)[]>();

        /// <summary>Serializable instance fields of the type and its [Serializable] base classes; base fields are qualified by the class name.</summary>
        static (string Key, FieldInfo Field)[] Fields(Type type)
        {
            lock (FieldCache)
            {
                if (FieldCache.TryGetValue(type, out var cached)) return cached;
                var result = new List<(string, FieldInfo)>();
                for (var level = type; level != null && level != typeof(object) && level != typeof(ValueType); level = level.BaseType)
                {
                    if (!level.IsSerializable && !ValueStructs.Contains(level)) continue;
                    foreach (var field in level.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        if (field.IsNotSerialized || typeof(Delegate).IsAssignableFrom(field.FieldType)) continue;
                        result.Add((level == type ? field.Name : level.Name + ":" + field.Name, field));
                    }
                }
                return FieldCache[type] = result.ToArray();
            }
        }

        static void InvokeCallbacks(object obj, Type attribute)
        {
            for (var level = obj.GetType(); level != null && level != typeof(object); level = level.BaseType)
                foreach (var method in level.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (method.IsDefined(attribute, false))
                        method.Invoke(obj, new object[] { Context });
        }

        sealed class Writer
        {
            readonly BinaryWriter _writer;
            readonly Dictionary<object, int> _objects = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
            readonly Dictionary<Type, int> _types = new Dictionary<Type, int>();
            readonly List<string> _path = new List<string>();

            public Writer(Stream stream) => _writer = new BinaryWriter(stream, Encoding.UTF8, true);

            public void WriteRoot(object root)
            {
                _writer.Write(Magic);
                _writer.Write(Version);
                WriteValue(root);
                _writer.Flush();
            }

            string Path => _path.Count == 0 ? "(root)" : string.Join(".", _path);

            void WriteValue(object value)
            {
                if (value == null || value is Delegate) { _writer.Write((byte)Tag.Null); return; }
                var type = value.GetType();
                if (value is string text) { _writer.Write((byte)Tag.String); _writer.Write(text); return; }
                if (type.IsEnum)
                {
                    if (!IsAllowed(type)) throw new ProjectFileException($"Typ {type.FullName} nelze uložit ({Path}).");
                    _writer.Write((byte)Tag.Enum);
                    WriteType(type);
                    _writer.Write(Type.GetTypeCode(type) == TypeCode.UInt64 ? unchecked((long)Convert.ToUInt64(value)) : Convert.ToInt64(value, CultureInfo.InvariantCulture));
                    return;
                }
                if (IsPrimitive(type))
                {
                    _writer.Write((byte)Tag.Primitive);
                    WriteType(type);
                    WritePrimitive(value);
                    return;
                }
                if (value is Color color)
                {
                    _writer.Write((byte)Tag.Color);
                    _writer.Write(color.ToArgb());
                    _writer.Write(color.IsKnownColor ? (int)color.ToKnownColor() : 0);
                    return;
                }
                if (!IsAllowed(type))
                    throw new ProjectFileException($"Typ {type.FullName} nelze uložit ({Path}).");
                if (type.IsValueType)
                {
                    _writer.Write((byte)Tag.Struct);
                    WriteType(type);
                    WriteBody(value, type);
                    return;
                }
                if (_objects.TryGetValue(value, out var id))
                {
                    _writer.Write((byte)Tag.Reference);
                    _writer.Write(id);
                    return;
                }
                _objects.Add(value, _objects.Count);
                _writer.Write((byte)Tag.Object);
                WriteType(type);
                WriteBody(value, type);
            }

            void WriteBody(object value, Type type)
            {
                if (type.IsArray || IsCollection(type))
                {
                    var items = ((IEnumerable)value).Cast<object>().ToList();
                    _writer.Write(items.Count);
                    for (var i = 0; i < items.Count; i++)
                        WriteMember("[" + i + "]", items[i]);
                    return;
                }
                if (IsKeyValuePair(type))
                {
                    WriteMember("Key", type.GetProperty("Key").GetValue(value));
                    WriteMember("Value", type.GetProperty("Value").GetValue(value));
                    return;
                }
                if (type == typeof(object)) return;
                InvokeCallbacks(value, typeof(OnSerializingAttribute));
                if (value is ISerializable serializable)
                {
                    var info = new SerializationInfo(type, new FormatterConverter());
                    serializable.GetObjectData(info, Context);
                    _writer.Write(info.MemberCount);
                    foreach (SerializationEntry entry in info)
                    {
                        _writer.Write(entry.Name);
                        WriteMember(entry.Name, entry.Value);
                    }
                }
                else
                {
                    var fields = Fields(type);
                    _writer.Write(fields.Length);
                    foreach (var (key, field) in fields)
                    {
                        _writer.Write(key);
                        WriteMember(key, field.GetValue(value));
                    }
                }
                InvokeCallbacks(value, typeof(OnSerializedAttribute));
            }

            void WriteMember(string name, object value)
            {
                _path.Add(name);
                WriteValue(value);
                _path.RemoveAt(_path.Count - 1);
            }

            void WriteType(Type type)
            {
                if (_types.TryGetValue(type, out var id)) { _writer.Write(id); return; }
                _writer.Write(-1);
                if (type.IsArray)
                {
                    _writer.Write((byte)TypeKind.Array);
                    WriteType(type.GetElementType());
                }
                else if (type.IsGenericType && !type.IsGenericTypeDefinition)
                {
                    _writer.Write((byte)TypeKind.Generic);
                    WriteType(type.GetGenericTypeDefinition());
                    var arguments = type.GetGenericArguments();
                    _writer.Write((byte)arguments.Length);
                    foreach (var argument in arguments) WriteType(argument);
                }
                else
                {
                    _writer.Write((byte)TypeKind.Named);
                    _writer.Write(type.Assembly.GetName().Name);
                    _writer.Write(type.FullName);
                }
                _types[type] = _types.Count;
            }

            void WritePrimitive(object value)
            {
                switch (value)
                {
                    case bool v: _writer.Write(v); break;
                    case char v: _writer.Write((ushort)v); break;
                    case sbyte v: _writer.Write(v); break;
                    case byte v: _writer.Write(v); break;
                    case short v: _writer.Write(v); break;
                    case ushort v: _writer.Write(v); break;
                    case int v: _writer.Write(v); break;
                    case uint v: _writer.Write(v); break;
                    case long v: _writer.Write(v); break;
                    case ulong v: _writer.Write(v); break;
                    case float v: _writer.Write(v); break;
                    case double v: _writer.Write(v); break;
                    case decimal v: _writer.Write(v); break;
                    case DateTime v: _writer.Write(v.ToBinary()); break;
                    case TimeSpan v: _writer.Write(v.Ticks); break;
                    case Guid v: _writer.Write(v.ToByteArray()); break;
                    default: throw new ProjectFileException("Nepodporovaný typ " + value.GetType());
                }
            }
        }

        sealed class Reader
        {
            readonly BinaryReader _reader;
            readonly List<object> _objects = new List<object>();
            readonly List<Type> _types = new List<Type>();
            readonly List<object> _completed = new List<object>();

            public Reader(Stream stream) => _reader = new BinaryReader(stream, Encoding.UTF8, true);

            public object ReadRoot()
            {
                if (_reader.ReadString() != Magic) throw new ProjectFileException("Neplatný formát dat projektu.");
                var version = _reader.ReadInt32();
                if (version > Version) throw new ProjectFileException("Projekt byl uložen novější verzí aplikace.");
                var root = ReadValue();
                foreach (var obj in _completed) InvokeCallbacks(obj, typeof(OnDeserializedAttribute));
                foreach (var obj in _completed) (obj as IDeserializationCallback)?.OnDeserialization(null);
                return root;
            }

            object ReadValue()
            {
                var tag = (Tag)_reader.ReadByte();
                switch (tag)
                {
                    case Tag.Null: return null;
                    case Tag.String: return _reader.ReadString();
                    case Tag.Enum:
                        {
                            var type = ReadType();
                            if (!type.IsEnum) throw new ProjectFileException("Očekáván výčtový typ: " + type);
                            var raw = _reader.ReadInt64();
                            return Type.GetTypeCode(type) == TypeCode.UInt64 ? Enum.ToObject(type, unchecked((ulong)raw)) : Enum.ToObject(type, raw);
                        }
                    case Tag.Primitive: return ReadPrimitive(ReadType());
                    case Tag.Color:
                        {
                            var argb = _reader.ReadInt32();
                            var known = _reader.ReadInt32();
                            return known != 0 ? Color.FromKnownColor((KnownColor)known) : Color.FromArgb(argb);
                        }
                    case Tag.Reference:
                        {
                            var id = _reader.ReadInt32();
                            if (id < 0 || id >= _objects.Count) throw new ProjectFileException("Neplatný odkaz v datech projektu.");
                            return _objects[id];
                        }
                    case Tag.Struct:
                        {
                            var type = ReadType();
                            if (!type.IsValueType) throw new ProjectFileException("Očekávána struktura: " + type);
                            if (IsKeyValuePair(type))
                            {
                                var key = ReadValue();
                                var value = ReadValue();
                                return Activator.CreateInstance(type, key, value);
                            }
                            var boxed = RuntimeHelpers.GetUninitializedObject(type);
                            ReadMembers(boxed, type);
                            return boxed;
                        }
                    case Tag.Object: return ReadObject(ReadType());
                    default: throw new ProjectFileException("Poškozená data projektu.");
                }
            }

            object ReadObject(Type type)
            {
                if (type.IsValueType) throw new ProjectFileException("Neočekávaná struktura: " + type);
                if (type.IsArray)
                {
                    var length = _reader.ReadInt32();
                    var array = Array.CreateInstance(type.GetElementType(), length);
                    _objects.Add(array);
                    for (var i = 0; i < length; i++) array.SetValue(ReadValue(), i);
                    return array;
                }
                if (IsCollection(type))
                {
                    var collection = Activator.CreateInstance(type);
                    _objects.Add(collection);
                    var itemType = type.GetGenericArguments().Length == 2
                        ? typeof(KeyValuePair<,>).MakeGenericType(type.GetGenericArguments())
                        : type.GetGenericArguments()[0];
                    var add = typeof(ICollection<>).MakeGenericType(itemType).GetMethod("Add");
                    var count = _reader.ReadInt32();
                    for (var i = 0; i < count; i++) add.Invoke(collection, new[] { ReadValue() });
                    return collection;
                }
                if (type == typeof(object))
                {
                    var plain = new object();
                    _objects.Add(plain);
                    return plain;
                }
                var obj = RuntimeHelpers.GetUninitializedObject(type);
                _objects.Add(obj);
                ReadMembers(obj, type);
                _completed.Add(obj);
                return obj;
            }

            void ReadMembers(object obj, Type type)
            {
                InvokeCallbacks(obj, typeof(OnDeserializingAttribute));
                var count = _reader.ReadInt32();
                if (typeof(ISerializable).IsAssignableFrom(type))
                {
                    var info = new SerializationInfo(type, new FormatterConverter());
                    for (var i = 0; i < count; i++)
                    {
                        var name = _reader.ReadString();
                        var value = ReadValue();
                        info.AddValue(name, value, value?.GetType() ?? typeof(object));
                    }
                    var constructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                        new[] { typeof(SerializationInfo), typeof(StreamingContext) }, null)
                        ?? throw new ProjectFileException($"Typ {type.FullName} nemá deserializační konstruktor.");
                    try { constructor.Invoke(obj, new object[] { info, Context }); }
                    catch (TargetInvocationException ex) { throw new ProjectFileException($"Chyba při načítání {type.FullName}: {ex.InnerException?.Message}", ex.InnerException); }
                    return;
                }
                var fields = Fields(type).ToDictionary(f => f.Key, f => f.Field, StringComparer.Ordinal);
                for (var i = 0; i < count; i++)
                {
                    var key = _reader.ReadString();
                    var value = ReadValue();
                    // Fields removed from the class since the file was saved are ignored, new fields keep their default.
                    if (!fields.TryGetValue(key, out var field)) continue;
                    if (value != null && !field.FieldType.IsInstanceOfType(value))
                    {
                        try { value = Convert.ChangeType(value, Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType, CultureInfo.InvariantCulture); }
                        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException) { continue; }
                    }
                    if (value == null && field.FieldType.IsValueType && Nullable.GetUnderlyingType(field.FieldType) == null) continue;
                    field.SetValue(obj, value);
                }
            }

            Type ReadType()
            {
                var id = _reader.ReadInt32();
                if (id >= 0)
                {
                    if (id >= _types.Count) throw new ProjectFileException("Neplatný typ v datech projektu.");
                    return _types[id];
                }
                Type type;
                switch ((TypeKind)_reader.ReadByte())
                {
                    case TypeKind.Array:
                        {
                            var element = ReadType();
                            if (!IsAllowedArgument(element)) throw Unsupported(element.FullName + "[]");
                            type = element.MakeArrayType();
                            break;
                        }
                    case TypeKind.Generic:
                        {
                            var definition = ReadType();
                            var arguments = new Type[_reader.ReadByte()];
                            for (var i = 0; i < arguments.Length; i++) arguments[i] = ReadType();
                            if (definition != typeof(KeyValuePair<,>) && !Collections.Contains(definition)) throw Unsupported(definition.FullName);
                            if (!arguments.All(IsAllowedArgument)) throw Unsupported(definition.FullName);
                            type = definition.MakeGenericType(arguments);
                            break;
                        }
                    case TypeKind.Named:
                        {
                            var assemblyName = _reader.ReadString();
                            var typeName = _reader.ReadString();
                            if (!KnownAssemblies.TryGetValue(assemblyName, out var assembly)) throw Unsupported(typeName + ", " + assemblyName);
                            type = assembly.GetType(typeName, false) ?? throw new ProjectFileException($"Typ {typeName} již v aplikaci neexistuje.");
                            var allowed = type.IsGenericTypeDefinition
                                ? type == typeof(KeyValuePair<,>) || Collections.Contains(type)
                                : IsAllowedArgument(type);
                            if (!allowed) throw Unsupported(typeName);
                            break;
                        }
                    default:
                        throw new ProjectFileException("Poškozená data projektu.");
                }
                _types.Add(type);
                return type;
            }

            static ProjectFileException Unsupported(string type) => new ProjectFileException($"Typ {type} nelze z projektu načíst.");

            object ReadPrimitive(Type type)
            {
                if (type == typeof(bool)) return _reader.ReadBoolean();
                if (type == typeof(char)) return (char)_reader.ReadUInt16();
                if (type == typeof(sbyte)) return _reader.ReadSByte();
                if (type == typeof(byte)) return _reader.ReadByte();
                if (type == typeof(short)) return _reader.ReadInt16();
                if (type == typeof(ushort)) return _reader.ReadUInt16();
                if (type == typeof(int)) return _reader.ReadInt32();
                if (type == typeof(uint)) return _reader.ReadUInt32();
                if (type == typeof(long)) return _reader.ReadInt64();
                if (type == typeof(ulong)) return _reader.ReadUInt64();
                if (type == typeof(float)) return _reader.ReadSingle();
                if (type == typeof(double)) return _reader.ReadDouble();
                if (type == typeof(decimal)) return _reader.ReadDecimal();
                if (type == typeof(DateTime)) return DateTime.FromBinary(_reader.ReadInt64());
                if (type == typeof(TimeSpan)) return new TimeSpan(_reader.ReadInt64());
                if (type == typeof(Guid)) return new Guid(_reader.ReadBytes(16));
                throw Unsupported(type.FullName);
            }
        }
    }
}
