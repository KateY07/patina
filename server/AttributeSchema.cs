using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tldb;

public sealed record FieldError(string Field, string Message);

public sealed class ApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class ValidationException(IReadOnlyList<FieldError> errors) : Exception("校验失败")
{
    public IReadOnlyList<FieldError> Errors { get; } = errors;

    public ValidationException(string field, string message) : this([new FieldError(field, message)]) { }
}

/// <summary>属性的定义与取值（契约 6.2、6.3）。</summary>
public static partial class AttributeSchema
{
    public static readonly string[] Types = ["text", "textarea", "integer", "number", "boolean", "date", "datetime", "select", "tags", "files", "user", "users"];

    /// <summary>只用于基本属性、不能新建的类型。</summary>
    public static bool IsBuiltInType(string? type) => type is "tags" or "files" or "user" or "users";

    static readonly HashSet<string> Reserved = ["time", "user", "user_id", "note", "item_code", "type"];

    [GeneratedRegex("^[a-z][a-z0-9_]{0,31}$")]
    private static partial Regex KeyRegex();

    // 标签名称：1–64 个字符，不含换行，首尾无空白（契约 5.3）
    [GeneratedRegex(@"^[^\r\n]{1,64}$")]
    private static partial Regex TagRegex();

    public static bool IsValidTag(string? s) => s is not null && s.Trim() == s && TagRegex().IsMatch(s);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DateRegex();

    // ───────────────────────── 属性定义 ─────────────────────────

    public static bool IsValidKey(string? key) => key is not null && KeyRegex().IsMatch(key) && !Reserved.Contains(key);

    /// <summary>校验属性定义列表并返回规范形式（补齐默认值、去掉未知设置、固定字段顺序）。</summary>
    public static JsonArray Normalize(JsonNode? input)
    {
        if (input is not JsonArray arr)
            throw new ValidationException("attributes", "属性定义必须是数组");

        var errors = new List<FieldError>();
        if (arr.Count > 500) errors.Add(new("attributes", "最多 500 个属性"));

        var result = new JsonArray();
        var keys = new HashSet<string>();
        for (var i = 0; i < arr.Count; i++)
        {
            var at = $"attributes[{i}]";
            if (arr[i] is not JsonObject o) { errors.Add(new(at, "必须是对象")); continue; }

            var key = Str(o, "key")?.Trim();
            var label = Str(o, "label")?.Trim();
            var type = Str(o, "type");
            var name = string.IsNullOrEmpty(label) ? $"第 {i + 1} 个属性" : $"属性「{label}」";

            if (key is null || !KeyRegex().IsMatch(key))
                errors.Add(new(at, $"{name}的 key 格式不正确：小写字母开头，只含小写字母、数字、下划线，最长 32 位"));
            else if (Reserved.Contains(key))
                errors.Add(new(at, $"{name}的 key「{key}」是保留名"));
            else if (!keys.Add(key))
                errors.Add(new(at, $"key「{key}」重复"));

            if (string.IsNullOrEmpty(label) || label.Length > 32)
                errors.Add(new(at, $"{name}的显示名必须为 1–32 个字符"));
            if (type is null || !Types.Contains(type))
            {
                errors.Add(new(at, $"{name}的类型不正确"));
                continue;
            }

            var n = new JsonObject
            {
                ["key"] = key,
                ["label"] = label,
                ["type"] = type,
            };
            var help = Str(o, "help")?.Trim();
            if (!string.IsNullOrEmpty(help))
            {
                if (help.Length > 100) errors.Add(new(at, $"{name}的录入提示最长 100 个字符"));
                n["help"] = help;
            }

            switch (type)
            {
                case "text":
                    n["max_length"] = IntSetting(o, "max_length", 100, 1, 200, name, at, errors);
                    break;
                case "textarea":
                    n["max_length"] = IntSetting(o, "max_length", 500, 1, 2000, name, at, errors);
                    break;
                case "integer":
                {
                    var min = Num(o, "min", name, at, errors);
                    var max = Num(o, "max", name, at, errors);
                    if (min is { } a && a != decimal.Truncate(a)) errors.Add(new(at, $"{name}的最小值必须是整数"));
                    if (max is { } b && b != decimal.Truncate(b)) errors.Add(new(at, $"{name}的最大值必须是整数"));
                    if (min > max) errors.Add(new(at, $"{name}的最小值大于最大值"));
                    if (min is not null) n["min"] = (long)min.Value;
                    if (max is not null) n["max"] = (long)max.Value;
                    Unit(o, n, name, at, errors);
                    break;
                }
                case "number":
                {
                    var min = Num(o, "min", name, at, errors);
                    var max = Num(o, "max", name, at, errors);
                    if (min > max) errors.Add(new(at, $"{name}的最小值大于最大值"));
                    if (min is not null) n["min"] = min;
                    if (max is not null) n["max"] = max;
                    n["decimals"] = IntSetting(o, "decimals", 2, 0, 6, name, at, errors);
                    Unit(o, n, name, at, errors);
                    break;
                }
                case "select":
                    n["options"] = Options(o, name, at, errors);
                    break;
            }
            result.Add(n);
        }

        if (errors.Count > 0) throw new ValidationException(errors);
        return result;
    }

    // ───────────────────────── 属性取值 ─────────────────────────

    public static JsonNode? ConvertValue(JsonObject def, JsonNode node, string label, out string? error)
    {
        error = null;
        var kind = node.GetValueKind();
        switch ((string)def["type"]!)
        {
            case "text":
            case "textarea":
            {
                if (kind != JsonValueKind.String) { error = $"「{label}」必须是文本"; return null; }
                var s = node.GetValue<string>().Trim();
                var max = (int)def["max_length"]!;
                if (s.Length > max) { error = $"「{label}」最长 {max} 个字符"; return null; }
                return s;
            }
            case "integer":
            {
                if (kind != JsonValueKind.Number || !node.AsValue().TryGetValue<long>(out var v))
                { error = $"「{label}」必须是整数"; return null; }
                if (def["min"] is { } min && v < (long)min) { error = $"「{label}」不能小于 {min}"; return null; }
                if (def["max"] is { } max && v > (long)max) { error = $"「{label}」不能大于 {max}"; return null; }
                return v;
            }
            case "number":
            {
                if (kind != JsonValueKind.Number || !node.AsValue().TryGetValue<decimal>(out var v))
                { error = $"「{label}」必须是数字"; return null; }
                var decimals = (int)def["decimals"]!;
                if (decimal.Round(v, decimals) != v) { error = $"「{label}」最多 {decimals} 位小数"; return null; }
                if (def["min"] is { } min && v < (decimal)min) { error = $"「{label}」不能小于 {min}"; return null; }
                if (def["max"] is { } max && v > (decimal)max) { error = $"「{label}」不能大于 {max}"; return null; }
                return v;
            }
            case "boolean":
                if (kind is not (JsonValueKind.True or JsonValueKind.False)) { error = $"「{label}」必须是是/否"; return null; }
                return kind == JsonValueKind.True;
            case "date":
            {
                var s = kind == JsonValueKind.String ? node.GetValue<string>().Trim() : null;
                if (s is null || !DateRegex().IsMatch(s) ||
                    !DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                { error = $"「{label}」必须是日期 YYYY-MM-DD"; return null; }
                return s;
            }
            case "datetime":
            {
                var s = kind == JsonValueKind.String ? node.GetValue<string>().Trim() : null;
                if (s is null || !TryParseUtc(s, out var t)) { error = $"「{label}」必须是 ISO 8601 时间"; return null; }
                return FormatUtc(t);
            }
            case "user":
                if (kind != JsonValueKind.Number || !node.AsValue().TryGetValue<long>(out var uid))
                { error = $"「{label}」必须是用户 id"; return null; }
                return uid;
            case "select":
            {
                var s = kind == JsonValueKind.String ? node.GetValue<string>() : null;
                var ok = s is not null && def["options"]!.AsArray().Any(op => (string)op!["value"]! == s);
                if (!ok) { error = $"「{label}」的取值不在选项中"; return null; }
                return s;
            }
        }
        error = $"「{label}」类型未知";
        return null;
    }

    public static bool IsEmpty(JsonNode? node) =>
        node is null ||
        (node.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(node.GetValue<string>()));

    // ───────────────────────── 时间 ─────────────────────────

    public static bool TryParseUtc(string s, out DateTime utc)
    {
        if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            utc = dto.UtcDateTime;
            return true;
        }
        utc = default;
        return false;
    }

    // 存入数据库的 JSON：中文等字符按原样保存，不转义为 \uXXXX（契约 5.4）
    static readonly JsonSerializerOptions DbJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ToDbJson(JsonNode node) => node.ToJsonString(DbJsonOptions);

    public static string FormatUtc(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // ───────────────────────── 设置项读取 ─────────────────────────

    public static string? Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    static bool Bool(JsonObject o, string name, bool fallback, string at, List<FieldError> errors)
    {
        var node = o[name];
        if (node is null) return fallback;
        var kind = node.GetValueKind();
        if (kind is JsonValueKind.True or JsonValueKind.False) return kind == JsonValueKind.True;
        errors.Add(new(at, $"{name} 必须是 true/false"));
        return fallback;
    }

    static decimal? Num(JsonObject o, string name, string label, string at, List<FieldError> errors)
    {
        var node = o[name];
        if (node is null) return null;
        if (node.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<decimal>(out var v)) return v;
        errors.Add(new(at, $"{label}的 {name} 必须是数字"));
        return null;
    }

    static int IntSetting(JsonObject o, string name, int fallback, int min, int max, string label, string at, List<FieldError> errors)
    {
        var v = Num(o, name, label, at, errors);
        if (v is null) return fallback;
        if (v != decimal.Truncate(v.Value) || v < min || v > max)
        {
            errors.Add(new(at, $"{label}的 {name} 必须是 {min}–{max} 之间的整数"));
            return fallback;
        }
        return (int)v.Value;
    }

    static void Unit(JsonObject o, JsonObject n, string label, string at, List<FieldError> errors)
    {
        var unit = Str(o, "unit")?.Trim();
        if (string.IsNullOrEmpty(unit)) return;
        if (unit.Length > 16) errors.Add(new(at, $"{label}的单位最长 16 个字符"));
        n["unit"] = unit;
    }

    static JsonArray Options(JsonObject o, string label, string at, List<FieldError> errors)
    {
        var result = new JsonArray();
        if (o["options"] is not JsonArray arr || arr.Count is < 1 or > 100)
        {
            errors.Add(new(at, $"{label}需要 1–100 个选项"));
            return result;
        }
        var values = new HashSet<string>();
        foreach (var item in arr)
        {
            if (item is not JsonObject op) { errors.Add(new(at, $"{label}的选项格式不正确")); continue; }
            var value = Str(op, "value")?.Trim();
            var text = Str(op, "label")?.Trim();
            if (string.IsNullOrEmpty(value) || value.Length > 64) { errors.Add(new(at, $"{label}的选项值必须为 1–64 个字符")); continue; }
            if (!values.Add(value)) { errors.Add(new(at, $"{label}的选项值「{value}」重复")); continue; }
            if (string.IsNullOrEmpty(text) || text.Length > 32) { errors.Add(new(at, $"{label}的选项「{value}」显示名必须为 1–32 个字符")); continue; }
            result.Add(new JsonObject { ["value"] = value, ["label"] = text });
        }
        return result;
    }
}
