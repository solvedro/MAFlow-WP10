using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Windows.UI.Xaml.Media
{
    public class ImageSource { }
}

namespace Windows.UI.Xaml.Media.Imaging
{
    public class BitmapImage : Windows.UI.Xaml.Media.ImageSource { }
}

namespace Windows.Data.Json
{
    public enum JsonValueType
    {
        Null,
        Boolean,
        Number,
        String,
        Array,
        Object
    }

    public interface IJsonValue
    {
        JsonValueType ValueType { get; }
        string GetString();
        double GetNumber();
        bool GetBoolean();
        JsonObject GetObject();
        JsonArray GetArray();
    }

    public class JsonValue : IJsonValue
    {
        private readonly object _val;
        public JsonValueType ValueType { get; }

        private JsonValue(JsonValueType type, object val)
        {
            ValueType = type;
            _val = val;
        }

        public static JsonValue CreateStringValue(string value) =>
            value == null ? CreateNullValue() : new JsonValue(JsonValueType.String, value);

        public static JsonValue CreateNumberValue(double value) =>
            new JsonValue(JsonValueType.Number, value);

        public static JsonValue CreateBooleanValue(bool value) =>
            new JsonValue(JsonValueType.Boolean, value);

        public static JsonValue CreateNullValue() =>
            new JsonValue(JsonValueType.Null, null);

        public string GetString() => _val as string ?? "";
        public double GetNumber() => _val is double d ? d : 0.0;
        public bool GetBoolean() => _val is bool b && b;
        public JsonObject GetObject() => throw new InvalidOperationException("Not an object");
        public JsonArray GetArray() => throw new InvalidOperationException("Not an array");
    }

    public class JsonArray : List<IJsonValue>, IJsonValue
    {
        public JsonValueType ValueType => JsonValueType.Array;
        public string GetString() => throw new InvalidOperationException();
        public double GetNumber() => throw new InvalidOperationException();
        public bool GetBoolean() => throw new InvalidOperationException();
        public JsonObject GetObject() => throw new InvalidOperationException();
        public JsonArray GetArray() => this;
    }

    public class JsonObject : Dictionary<string, IJsonValue>, IJsonValue
    {
        public JsonValueType ValueType => JsonValueType.Object;
        public string GetString() => throw new InvalidOperationException();
        public double GetNumber() => throw new InvalidOperationException();
        public bool GetBoolean() => throw new InvalidOperationException();
        public JsonObject GetObject() => this;
        public JsonArray GetArray() => throw new InvalidOperationException();

        public static JsonObject Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new FormatException("Root JSON element is not an object");
            return (JsonObject)ConvertElement(doc.RootElement);
        }

        public static bool TryParse(string json, out JsonObject result)
        {
            try
            {
                result = Parse(json);
                return true;
            }
            catch
            {
                result = null;
                return false;
            }
        }

        private static IJsonValue ConvertElement(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    var obj = new JsonObject();
                    foreach (var prop in el.EnumerateObject())
                        obj[prop.Name] = ConvertElement(prop.Value);
                    return obj;
                case JsonValueKind.Array:
                    var arr = new JsonArray();
                    foreach (var item in el.EnumerateArray())
                        arr.Add(ConvertElement(item));
                    return arr;
                case JsonValueKind.String:
                    return JsonValue.CreateStringValue(el.GetString());
                case JsonValueKind.Number:
                    return JsonValue.CreateNumberValue(el.GetDouble());
                case JsonValueKind.True:
                    return JsonValue.CreateBooleanValue(true);
                case JsonValueKind.False:
                    return JsonValue.CreateBooleanValue(false);
                default:
                    return JsonValue.CreateNullValue();
            }
        }
    }
}
