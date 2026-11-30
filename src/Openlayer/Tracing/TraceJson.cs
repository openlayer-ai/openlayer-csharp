using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Kiota.Abstractions.Serialization;

namespace Openlayer.Tracing
{
    /// <summary>Converts trace values (your inputs, outputs and metadata) to JSON for the data stream.</summary>
    internal static class TraceJson
    {
        private const int MaxDepth = 64;

        private static readonly JsonSerializerOptions s_options = new JsonSerializerOptions
        {
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            MaxDepth = MaxDepth,
        };

        /// <summary>
        /// The root step's inputs as columns: a dictionary keeps its keys, an object gives one
        /// column per public property, and any other value becomes the <c>input</c> column.
        /// </summary>
        public static IDictionary<string, object?> InputsAsDictionary(object? inputs)
        {
            var result = new Dictionary<string, object?>();
            switch (inputs)
            {
                case null:
                    return result;
                case IDictionary<string, object?> typed:
                    foreach (var pair in typed) result[pair.Key] = pair.Value;
                    return result;
                case IDictionary dictionary:
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        result[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = entry.Value;
                    }

                    return result;
            }

            if (IsScalar(inputs) || inputs is IEnumerable)
            {
                result["input"] = inputs;
                return result;
            }

            var element = TrySerialize(inputs);
            if (element.HasValue && element.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.Value.EnumerateObject())
                {
                    result[property.Name] = property.Value.Clone();
                }
            }
            else
            {
                result["input"] = inputs;
            }

            return result;
        }

        public static IDictionary<string, object> ToAdditionalData(IDictionary<string, object?> row)
        {
            var data = new Dictionary<string, object>();
            foreach (var pair in row)
            {
                data[pair.Key] = ToUntyped(pair.Value, 0);
            }

            return data;
        }

        public static UntypedNode ToUntyped(object? value, int depth)
        {
            if (depth > MaxDepth)
            {
                return new UntypedString("<max depth exceeded>");
            }

            switch (value)
            {
                case null: return new UntypedNull();
                case UntypedNode node: return node;
                case string s: return new UntypedString(s);
                case bool b: return new UntypedBoolean(b);
                case char c: return new UntypedString(c.ToString());
                case byte or sbyte or short or ushort or int or uint or long:
                    return new UntypedLong(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                case ulong ul: return ul <= long.MaxValue ? new UntypedLong((long)ul) : (UntypedNode)new UntypedDouble(ul);
                case float f: return Finite(f);
                case double d: return Finite(d);
                case decimal m: return new UntypedDouble((double)m);
                case Guid g: return new UntypedString(g.ToString());
                case DateTimeOffset dto: return new UntypedString(dto.ToString("o", CultureInfo.InvariantCulture));
                case DateTime dt: return new UntypedString(dt.ToString("o", CultureInfo.InvariantCulture));
                case TimeSpan ts: return new UntypedString(ts.ToString("c", CultureInfo.InvariantCulture));
                case Enum e: return new UntypedString(e.ToString());
                case Uri uri: return new UntypedString(uri.ToString());
                case JsonElement element: return FromElement(element, depth);
                case IDictionary<string, object?> typed:
                    return new UntypedObject(typed.ToDictionary(p => p.Key, p => ToUntyped(p.Value, depth + 1)));
                case IDictionary dictionary:
                    {
                        var map = new Dictionary<string, UntypedNode>();
                        foreach (DictionaryEntry entry in dictionary)
                        {
                            map[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = ToUntyped(entry.Value, depth + 1);
                        }

                        return new UntypedObject(map);
                    }
                case byte[] bytes: return new UntypedString(Convert.ToBase64String(bytes));
                case IEnumerable items:
                    {
                        var list = new List<UntypedNode>();
                        foreach (var item in items)
                        {
                            list.Add(ToUntyped(item, depth + 1));
                        }

                        return new UntypedArray(list);
                    }
            }

            var serialized = TrySerialize(value);
            return serialized.HasValue
                ? FromElement(serialized.Value, depth)
                : new UntypedString(value.ToString() ?? string.Empty);
        }

        private static UntypedNode Finite(double d) =>
            double.IsNaN(d) || double.IsInfinity(d) ? new UntypedNull() : (UntypedNode)new UntypedDouble(d);

        private static bool IsScalar(object value) =>
            value is string || value is bool || value is char || value is Enum || value is Guid
            || value is DateTime || value is DateTimeOffset || value is TimeSpan || value is Uri
            || value.GetType().IsPrimitive || value is decimal;

        private static JsonElement? TrySerialize(object value)
        {
            try
            {
                return JsonSerializer.SerializeToElement(value, value.GetType(), s_options);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static UntypedNode FromElement(JsonElement element, int depth)
        {
            if (depth > MaxDepth)
            {
                return new UntypedString("<max depth exceeded>");
            }

            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    var map = new Dictionary<string, UntypedNode>();
                    foreach (var property in element.EnumerateObject())
                    {
                        map[property.Name] = FromElement(property.Value, depth + 1);
                    }

                    return new UntypedObject(map);
                case JsonValueKind.Array:
                    return new UntypedArray(element.EnumerateArray().Select(e => FromElement(e, depth + 1)).ToList());
                case JsonValueKind.String:
                    return new UntypedString(element.GetString());
                case JsonValueKind.Number:
                    return element.TryGetInt64(out var l) ? new UntypedLong(l) : (UntypedNode)new UntypedDouble(element.GetDouble());
                case JsonValueKind.True:
                    return new UntypedBoolean(true);
                case JsonValueKind.False:
                    return new UntypedBoolean(false);
                default:
                    return new UntypedNull();
            }
        }
    }
}
