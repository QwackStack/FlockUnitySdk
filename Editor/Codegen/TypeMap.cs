using Flock.Models;

namespace Flock.Editor.Codegen
{
    internal static class TypeMap
    {
        // Maps a primitive type string from the flattened typed-schema to a C# type.
        // Composite types ("object", "list"/"array", "dict") are walked structurally by
        // SchemaPropertyEmitter and never pass through here.
        public static string MapPrimitiveTypeString(string typeString)
        {
            // An optional field arrives as "datetime?" / "integer?". Without stripping the marker the whole
            // field was written off as an unknown type and silently skipped.
            bool optional = TypedSchema.IsNullableType(typeString);
            string mapped = MapBase(TypedSchema.BaseTypeOf(typeString));
            if (mapped == null)
                return null;

            // Only value types need the C# nullable marker; string is already nullable.
            return optional && mapped != "string" ? mapped + "?" : mapped;
        }

        private static string MapBase(string normalized)
        {
            switch (normalized)
            {
                case "string":    return "string";
                // The server's whole numbers and decimals have no 32-bit limit, so neither do the generated ones.
                case "integer":
                case "int":
                case "long":
                case "int64":     return "long";
                case "float":
                case "number":
                case "double":    return "double";
                case "boolean":
                case "bool":      return "bool";
                case "datetime":
                case "date":
                case "timestamp": return "DateTime";
                default:          return null;
            }
        }
    }
}
