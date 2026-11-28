using System;
using System.Collections;
using System.Collections.Generic;
using System.Text.Json;

namespace DofuxyaManager
{
    // JSON des echanges avec le site (System.Text.Json). Les reponses sont rendues avec les memes types que
    // l'ancien JavaScriptSerializer du .NET Framework : objet = Dictionary<string, object>, tableau =
    // ArrayList, nombre entier = int (long s'il depasse), nombre a virgule = decimal.
    internal static class Json
    {
        public static string Serialize(object value)
        {
            return JsonSerializer.Serialize(value);
        }

        // Objet JSON lu, ou null si le texte n'est pas un objet JSON valide.
        public static Dictionary<string, object> DeserializeObject(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                using (JsonDocument document = JsonDocument.Parse(text))
                {
                    return Convert(document.RootElement) as Dictionary<string, object>;
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static object Convert(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    Dictionary<string, object> map = new Dictionary<string, object>();
                    foreach (JsonProperty property in element.EnumerateObject()) map[property.Name] = Convert(property.Value);
                    return map;
                case JsonValueKind.Array:
                    ArrayList list = new ArrayList();
                    foreach (JsonElement item in element.EnumerateArray()) list.Add(Convert(item));
                    return list;
                case JsonValueKind.String:
                    return element.GetString();
                case JsonValueKind.Number:
                    int small;
                    if (element.TryGetInt32(out small)) return small;
                    long big;
                    if (element.TryGetInt64(out big)) return big;
                    decimal exact;
                    if (element.TryGetDecimal(out exact)) return exact;
                    return element.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                default:
                    return null;
            }
        }
    }
}
