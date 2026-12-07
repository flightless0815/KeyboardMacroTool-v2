using System.Diagnostics;
using System.Text.Json;
using Kmt.Contracts.Actions;

namespace Kmt.Plugins.OpenApp;

/// <summary>
/// 打开程序插件：一个动作 <c>open_app</c>（启动一个或多个程序）。
///
/// 它没有任何特殊地位：与第三方插件同一套契约、同一条加载路径、同样的失败处理。
/// 参数界面完全由下面声明的字段决定 —— 宿主与界面都不认识这个动作。
/// </summary>
public sealed class OpenAppModule : IPluginModule
{
    public int ContractVersion => ActionContract.Version;

    public string Id => "open_app";

    public IEnumerable<IMacroAction> CreateActions() => new IMacroAction[] { new OpenAppAction() };

    /// <summary>
    /// 启动一个或多个程序（会真的启动，因此不允许试运行）。
    ///
    /// 声明 <see cref="IActionTimeoutBudget"/>（0.1.5）：启动慢的程序（大型游戏、CAD 这类）
    /// 会阻塞到超过全局默认的 2 秒，被记成"动作执行失败（timeout）"并计入插件失败数 ——
    /// 连续 5 次就会把这个插件熔断（本会话内所有"打开程序"失效）。真机实测出现过这种误报，
    /// 所以它和 Shell 插件一样按参数声明自己的等待上限。
    /// </summary>
    private sealed class OpenAppAction : IMacroAction, IActionTimeoutBudget
    {
        /// <summary>默认等待上限（毫秒）：够慢程序启动，又不至于让使用者等太久。</summary>
        public const int DefaultTimeoutMs = 10_000;

        /// <summary>等待上限的取值范围（与字段描述里的 Min/Max 保持一致）。</summary>
        public const int MinTimeoutMs = 1_000;
        public const int MaxTimeoutMs = 60_000;

        private const string FieldHint =
            "每行一个目标；写「路径|参数」可以带启动参数（参数可省略）。\n" +
            "例如：\nD:\\Demo\\app.exe|--silent\nnotepad.exe";

        public ActionDescriptor Describe() => new(
            "open_app",
            "打开程序",
            "启动一个或多个程序（会真的启动，因此默认不允许试运行）",
            AllowTryRun: false,
            new[]
            {
                new ActionFieldDescriptor("launches", "要打开的程序", ActionFieldType.MultilineText,
                    Required: true, Group: "目标", Hint: FieldHint),

                new ActionFieldDescriptor("timeoutMs", "等待上限（毫秒）", ActionFieldType.Integer,
                    DefaultValue: ActionJson.Of(DefaultTimeoutMs), Group: "目标",
                    Hint: "启动慢的程序（大型程序 这类）用得上：在这个时间内没启动完不算失败。" +
                          "留空按 10000 处理。",
                    Min: MinTimeoutMs, Max: MaxTimeoutMs),

                new ActionFieldDescriptor("elevate", "以管理员身份启动", ActionFieldType.Boolean,
                    DefaultValue: ActionJson.Of(false), Group: "目标",
                    Hint: "「要求管理员权限」的程序（manifest 里写 requireAdministrator 的）必须勾它。" +
                          "不勾则跟随引擎：引擎是普通权限就是普通权限；引擎是提权运行的，从 0.1.5.2 起" +
                          "会被**降回普通权限**（不再连坐）。引擎已提权时勾它不弹 UAC，否则走 runas 弹一次 UAC。"),
            });

        /// <summary>本次执行允许用多久（宿主取 max(全局超时, 这个值)；由动作声明的超时不计入熔断）。</summary>
        public int TimeoutMs(ActionParameters parameters) =>
            Math.Clamp(parameters.GetInt("timeoutMs", DefaultTimeoutMs), MinTimeoutMs, MaxTimeoutMs);

        public ActionValidation Validate(ActionParameters parameters) =>
            parameters.GetStringList("launches").Count == 0
                ? ActionValidation.Invalid("至少要填一个要打开的程序")
                : ActionValidation.Valid;

        /// <summary>
        /// 旧字段归并（v1/v2/v3 里这个动作有四种写法）：launches 真数组、**"字符串里装着 JSON 数组"**、
        /// path+args、以及单条 path。统一成"每行一个目标"的文本 —— 这条规则属于插件，宿主不认 open_app。
        ///
        /// 第二种写法不是假想：v2 配置里 launches 的值就是转义过的 JSON 文本
        /// （`"launches": "[{\"Path\":\"…\",\"Args\":\"…\"}]"`），实测用户配置正是这样。
        /// 只按真数组处理的话，那段 JSON 会被当成"一行路径"原样塞回去 —— 宏从此启动不起来了。
        /// </summary>
        public ActionParameters? Normalize(ActionParameters parameters)
        {
            string current = parameters.GetString("launches");
            string legacyPath = parameters.GetString("path");
            string legacyArgs = parameters.GetString("args");
            bool hasLegacyFields = legacyPath.Length > 0 || legacyArgs.Length > 0;

            List<string>? legacyTargets = ReadLegacyTargets(parameters.Raw("launches"));

            // 既不是旧形状、也没有旧字段：新写法（或空）—— 返回 null 表示"无需改动"（幂等）
            if (legacyTargets is null && !hasLegacyFields) return null;

            var lines = new List<string>();
            if (legacyTargets is not null) lines.AddRange(legacyTargets);
            else if (current.Length > 0) lines.AddRange(Split(current));

            // path/args 是旧写法里的"单条目标"：只有 launches 为空时才用它兜底，否则它只是重复信息
            if (lines.Count == 0 && legacyPath.Length > 0) lines.Add(Compose(legacyPath, legacyArgs));

            lines = lines.Where(line => line.Length > 0).ToList();

            var normalized = parameters.Clone();
            if (lines.Count == 0) normalized.Remove("launches");
            else normalized.Set("launches", string.Join("\n", lines));

            normalized.Remove("path");
            normalized.Remove("args");
            return normalized;
        }

        /// <summary>
        /// 读旧的数组形状；返回 null 表示"这不是旧数组"（普通文本或没有这个字段）。
        /// </summary>
        private static List<string>? ReadLegacyTargets(JsonElement? raw)
        {
            if (raw is not { } value) return null;

            if (value.ValueKind == JsonValueKind.Array) return ReadTargets(value);

            // "字符串里的 JSON 数组"：只有它确实解析成数组时才算旧形状，
            // 否则就是普通文本（`"launches": "notepad.exe"` 这种单行写法，以及以 [ 开头的路径）。
            if (value.ValueKind != JsonValueKind.String) return null;

            string text = (value.GetString() ?? "").Trim();
            if (text.Length < 2 || text[0] != '[') return null;

            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                return document.RootElement.ValueKind == JsonValueKind.Array ? ReadTargets(document.RootElement) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static List<string> ReadTargets(JsonElement array)
        {
            var lines = new List<string>();

            foreach (JsonElement item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) lines.Add(Compose(item.GetString(), ""));
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    lines.Add(Compose(ReadProperty(item, "path"), ReadProperty(item, "args")));
                }
            }

            return lines;
        }

        public Task ExecuteAsync(IActionContext context, ActionParameters parameters, CancellationToken cancellationToken)
        {
            bool elevate = parameters.GetBool("elevate");

            foreach (string line in Split(parameters.GetString("launches")))
            {
                cancellationToken.ThrowIfCancellationRequested();

                int separator = line.IndexOf('|');
                string path = (separator < 0 ? line : line[..separator]).Trim().Trim('"');
                string args = separator < 0 ? "" : line[(separator + 1)..].Trim();

                if (path.Length == 0) continue;

                if (elevate) LaunchElevated(context, path, args);
                else context.Launch(path, args);
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// 以管理员身份启动（runas，会弹 UAC）。
        ///
        /// 为什么放在插件里而不扩 <see cref="IActionContext"/>：宿主的契约只提供"启动一个程序"，
        /// 而"带 runas 动词启动"是 BCL 的 <see cref="ProcessStartInfo.Verb"/>（不是 P/Invoke、
        /// 也不涉及输入注入）；为它扩契约会让宿主与所有自测替身一起改 —— 不值得（0.1.5.1 的取舍）。
        /// </summary>
        private static void LaunchElevated(IActionContext context, string path, string arguments)
        {
            var info = new ProcessStartInfo
            {
                FileName = path,
                Arguments = arguments ?? "",
                UseShellExecute = true,
                Verb = "runas",
            };

            try
            {
                Process.Start(info);
                context.Log($"以管理员身份启动：{path}");
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                throw new InvalidOperationException(
                    $"「{System.IO.Path.GetFileName(path)}」的管理员授权被取消（UAC）：这次没有启动。", ex);
            }
        }

        private static IReadOnlyList<string> Split(string? text) =>
            (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private static string Compose(string? path, string? args)
        {
            string cleanPath = (path ?? "").Trim().Trim('"');
            string cleanArgs = (args ?? "").Trim();
            if (cleanPath.Length == 0) return "";
            return cleanArgs.Length == 0 ? cleanPath : $"{cleanPath}|{cleanArgs}";
        }

        /// <summary>旧配置里每个目标的写法是 <c>{"Path":"…","Args":"…"}</c>；大小写不敏感地取。</summary>
        private static string ReadProperty(JsonElement item, string name)
        {
            foreach (JsonProperty property in item.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String)
                {
                    return property.Value.GetString() ?? "";
                }
            }

            return "";
        }
    }
}
