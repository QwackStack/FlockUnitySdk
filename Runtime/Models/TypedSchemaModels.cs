using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Flock.Models
{
    public class TypedSchema
    {
        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("field_name")]
        public string FieldName { get; set; }

        [JsonProperty("type_name")]
        public string TypeName { get; set; }

        [JsonProperty("schema")]
        [JsonConverter(typeof(TypedSchemaChildConverter))]
        public object Schema { get; set; }

        public TypedSchema SchemaAsSingle() => Schema as TypedSchema;
        public List<TypedSchema> SchemaAsList() => Schema as List<TypedSchema>;

        /// <summary>The type trimmed, in lower case and without its nullable marker, so "List?" reads as "list".</summary>
        internal static string BaseTypeOf(string type)
        {
            string normalized = (type ?? "").Trim().ToLowerInvariant();
            return normalized.EndsWith("?", StringComparison.Ordinal)
                ? normalized.Substring(0, normalized.Length - 1).TrimEnd()
                : normalized;
        }

        /// <summary>True when the type carries the nullable marker, as "integer?" does.</summary>
        internal static bool IsNullableType(string type) => (type ?? "").Trim().EndsWith("?", StringComparison.Ordinal);
    }

    public class DataField
    {
        [JsonProperty("type")]
        public string Type { get; set; }

        [JsonProperty("field_name")]
        public string FieldName { get; set; }

        [JsonProperty("type_name")]
        public string TypeName { get; set; }

        [JsonProperty("value")]
        [JsonConverter(typeof(DataFieldValueConverter))]
        public object Value { get; set; }

        public List<DataField> ValueAsList() => Value as List<DataField>;
        public Dictionary<string, DataField> ValueAsDict() => Value as Dictionary<string, DataField>;

        /// <summary>
        /// Returns <see cref="Value"/> converted to <typeparamref name="T"/>. JSON numbers
        /// deserialize boxed as <c>long</c> (integers) or <c>double</c> (decimals), so a
        /// direct cast like <c>(int)Value</c> throws <see cref="InvalidCastException"/> —
        /// use this instead. Returns <c>default</c> when <see cref="Value"/> is null;
        /// throws when no conversion exists (e.g. <c>GetValue&lt;int&gt;()</c> on text).
        /// </summary>
        public T GetValue<T>()
        {
            object raw = Value;

            if (raw == null)
                return default;

            if (raw is T typed)
                return typed;

            if (raw is JToken token)
                return token.ToObject<T>();

            Type target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(raw, target, CultureInfo.InvariantCulture);
        }
    }

    public static class DataFieldExtensions
    {
        public static JObject ToFlatObject(this IList<DataField> fields)
        {
            JObject obj = new JObject();
            if (fields == null) return obj;
            foreach (DataField f in fields)
            {
                if (f == null || string.IsNullOrEmpty(f.FieldName)) continue;
                obj[f.FieldName] = ToJToken(f);
            }
            return obj;
        }

        private static JToken ToJToken(DataField field)
        {
            if (field == null || field.Value == null) return JValue.CreateNull();
            string type = TypedSchema.BaseTypeOf(field.Type);

            if (type == "object" && field.Value is IList<DataField> objFields)
                return ToFlatObject(objFields);

            if ((type == "list" || type == "array") && field.Value is IList<DataField> listItems)
            {
                JArray arr = new JArray();
                foreach (DataField item in listItems) arr.Add(ToJToken(item));
                return arr;
            }

            if (type == "dict" && field.Value is IDictionary<string, DataField> dict)
            {
                JObject dictObj = new JObject();
                foreach (KeyValuePair<string, DataField> kv in dict) dictObj[kv.Key] = ToJToken(kv.Value);
                return dictObj;
            }

            return JToken.FromObject(field.Value);
        }
    }

    public static class TypedSchemaExtensions
    {
        public static List<DataField> ToDataFieldList(this IReadOnlyList<TypedSchema> schema, object poco)
        {
            if (schema == null || poco == null) return new List<DataField>();
            return BuildFields(JObject.FromObject(poco), schema);
        }

        private static List<DataField> BuildFields(JObject obj, IReadOnlyList<TypedSchema> schema)
        {
            List<DataField> result = new List<DataField>();
            foreach (TypedSchema field in schema)
            {
                if (field == null || string.IsNullOrEmpty(field.FieldName)) continue;
                JToken token = obj[field.FieldName];
                result.Add(new DataField
                {
                    Type = field.Type,
                    FieldName = field.FieldName,
                    TypeName = field.TypeName,
                    Value = ConvertJToken(token, field)
                });
            }
            return result;
        }

        private static object ConvertJToken(JToken token, TypedSchema schema)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            string type = TypedSchema.BaseTypeOf(schema.Type);

            if (type == "object")
            {
                List<TypedSchema> children = schema.SchemaAsList();
                // With no fields to read it by, the value goes back as it came.
                if (children == null || !(token is JObject jo)) return token;
                return BuildFields(jo, children);
            }

            if (type == "list" || type == "array")
            {
                TypedSchema element = schema.SchemaAsSingle();
                if (element == null || !(token is JArray arr)) return token;
                List<DataField> list = new List<DataField>();
                foreach (JToken el in arr)
                {
                    list.Add(new DataField
                    {
                        Type = element.Type,
                        FieldName = element.FieldName ?? "",
                        TypeName = element.TypeName ?? "",
                        Value = ConvertJToken(el, element)
                    });
                }
                return list;
            }

            if (type == "dict")
            {
                TypedSchema valueSchema = schema.SchemaAsSingle();
                if (valueSchema == null || !(token is JObject dictObj)) return token;
                Dictionary<string, DataField> dict = new Dictionary<string, DataField>();
                foreach (JProperty prop in dictObj.Properties())
                {
                    dict[prop.Name] = new DataField
                    {
                        Type = valueSchema.Type,
                        FieldName = valueSchema.FieldName ?? "",
                        TypeName = valueSchema.TypeName ?? "",
                        Value = ConvertJToken(prop.Value, valueSchema)
                    };
                }
                return dict;
            }

            return token is JValue value ? value.Value : token;
        }
    }

    /// <summary>Reads a config's or template's fields as the list the server sends today, or as the plain map ("max_health": 50) rows saved long ago still hold.</summary>
    internal class DataFieldListConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(List<DataField>);
        public override bool CanWrite => false;

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            JToken token = JToken.Load(reader);
            return token is JObject map ? FieldsOf(map) : token.ToObject<List<DataField>>(serializer);
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => throw new NotSupportedException();

        private static List<DataField> FieldsOf(JObject map)
        {
            List<DataField> fields = new List<DataField>();
            foreach (JProperty property in map.Properties())
                fields.Add(FieldOf(property.Name, property.Value));
            return fields;
        }

        private static DataField FieldOf(string name, JToken value)
        {
            DataField field = new DataField { FieldName = name, TypeName = "" };
            switch (value.Type)
            {
                case JTokenType.Object:
                    field.Type = "object";
                    field.Value = FieldsOf((JObject)value);
                    return field;
                case JTokenType.Array:
                    List<DataField> items = new List<DataField>();
                    foreach (JToken item in (JArray)value)
                        items.Add(FieldOf("", item));
                    field.Type = "list";
                    field.Value = items;
                    return field;
                default:
                    field.Type = TypeOf(value.Type);
                    field.Value = ((JValue)value).Value;
                    return field;
            }
        }

        private static string TypeOf(JTokenType type)
        {
            switch (type)
            {
                case JTokenType.Integer: return "integer";
                case JTokenType.Float:   return "float";
                case JTokenType.Boolean: return "boolean";
                case JTokenType.Date:    return "datetime";
                default:                 return "string";
            }
        }
    }

    /// <summary>Reads a schema as the list the server sends today, or as the plain map of names to types ("features": "list") rows saved long ago still hold.</summary>
    internal class TypedSchemaListConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(List<TypedSchema>);
        public override bool CanWrite => false;

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            JToken token = JToken.Load(reader);
            return token is JObject map ? SchemaOf(map) : token.ToObject<List<TypedSchema>>(serializer);
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => throw new NotSupportedException();

        private static List<TypedSchema> SchemaOf(JObject map)
        {
            List<TypedSchema> schema = new List<TypedSchema>();
            foreach (JProperty property in map.Properties())
            {
                JObject nested = property.Value as JObject;
                schema.Add(new TypedSchema
                {
                    FieldName = property.Name,
                    TypeName = "",
                    Type = nested != null ? "object" : property.Value.Type == JTokenType.String ? (string)property.Value : "",
                    Schema = nested != null ? SchemaOf(nested) : null
                });
            }
            return schema;
        }
    }

    internal class TypedSchemaChildConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(object);

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            JToken token = JToken.Load(reader);
            switch (token.Type)
            {
                case JTokenType.Null:   return null;
                case JTokenType.Array:  return token.ToObject<List<TypedSchema>>(serializer);
                case JTokenType.Object: return token.ToObject<TypedSchema>(serializer);
                default:                return null;
            }
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            => serializer.Serialize(writer, value);
    }

    internal class DataFieldValueConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType) => objectType == typeof(object);

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            JToken token = JToken.Load(reader);
            switch (token.Type)
            {
                case JTokenType.Null:   return null;
                case JTokenType.Array:  return token.Children().All(IsAField) ? token.ToObject<List<DataField>>(serializer) : (object)token;
                case JTokenType.Object: return ((JObject)token).PropertyValues().All(IsAField) ? token.ToObject<Dictionary<string, DataField>>(serializer) : (object)token;
                default:                return ((JValue)token).Value;
            }
        }

        // A value no field describes was kept as the game's own JSON, and stays so.
        private static bool IsAField(JToken token)
            => token is JObject field && field.ContainsKey("type") && field.ContainsKey("field_name") && field.ContainsKey("value");

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            => serializer.Serialize(writer, value);
    }
}
