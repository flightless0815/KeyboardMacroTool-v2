using System.Text.Encodings.Web;
using System.Text.Json;
using Kmt.Core.Config;

namespace Kmt.Infrastructure.Config;

/// <summary>一次配置加载的结果。加载失败时不会静默降级 —— 见 <see cref="IsHealthy"/>。</summary>
/// <param name="Document">可用文档（当前版本）；不可信时是一个空骨架，调用方必须先看 <see cref="IsHealthy"/>。</param>
/// <param name="MigratedFromLegacy">本次是否从旧 `macros.json`（v1）迁移而来（迁移后需要落盘）。</param>
/// <param name="MigratedFromOlderVersion">本次是否从旧版 engine.json 迁移而来（v2/v3 → 当前版本）。</param>
/// <param name="SourceVersion">读到的原始版本号（-1 表示缺失/非法）。</param>
/// <param name="SourcePath">配置来源路径。</param>
/// <param name="Error">不可信时的原因（引擎进入只读模式，绝不保存）。</param>
/// <param name="Warnings">迁移、拆分与归一化过程中的修正（要写进日志，界面也要能显示）。</param>
public sealed record ConfigLoadResult(
    PresetDocument Document,
    bool MigratedFromLegacy,
    bool MigratedFromOlderVersion,
    int SourceVersion,
    string? SourcePath,
    string? Error,
    IReadOnlyList<string> Warnings)
{
    /// <summary>加载是否可信。不可信时引擎必须进入只读模式，禁止任何保存。</summary>
    public bool IsHealthy => Error is null;

    /// <summary>是否需要在加载后把迁移结果落盘。</summary>
    public bool NeedsSave => IsHealthy && (MigratedFromLegacy || MigratedFromOlderVersion);
}

/// <summary>
/// 配置存取（v4：按顶层预设拆文件）。规则：
///   - **读**：`engine.json` 是索引（settings + presets[{id,name,file}]），宏在各
///     `presets/&lt;id&gt;.json` 里；读到 v3（单文件聚合）就地升级到 v4；读到 v2/v1 链式迁移；
///     读到**比引擎更新的版本号直接拒绝**并进入只读模式；
///   - **写**：多文件**原子写** —— 先把所有文件写成 `.tmp`，全部成功后再逐个替换；
///     任一步失败就**回滚到写入前的快照**（磁盘上绝不留下半套配置）；替换前整目录快照进 `backups/`；
///   - **不删数据**：不再被引用的旧预设文件会被**移进备份目录**而不是删掉；
///   - 解析失败/版本过新：保留原文件、报告错误、禁止保存 —— 绝不把用户配置清空。
///
/// 为什么"多文件"这件事要这么小心：单文件时代原子性靠 `File.Replace` 一次搞定；
/// 现在是"索引 + N 个预设文件"，任意一步失败都可能留下"索引指向不存在的文件"这种半套状态，
/// 而那在下次启动时表现为"某个顶层忽然空了"。所以写入顺序、失败回滚、备份都必须显式做出来并有测试。
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private const int MaxBackups = 20;

    /// <summary>
    /// 把配置文档转成 <see cref="JsonElement"/>，供 IPC 的 <c>GetState</c> 原样交给客户端。
    /// 与落盘共用 <see cref="PresetDocumentJson"/> 的同一套选项：界面拿到的 JSON 与磁盘上的
    /// 不会出现"两套字段名/两套转义"的偏差（这个偏差会让差异计算与备份对比全部失真）。
    /// </summary>
    public static JsonElement ToJsonElement(PresetDocument document) => PresetDocumentJson.ToJsonElement(document);

    public ConfigStore(string configDirectory)
    {
        ConfigDirectory = configDirectory;
        EngineConfigPath = Path.Combine(configDirectory, PresetIndexDocument.FileName);
        PresetDirectory = Path.Combine(configDirectory, PresetIndexDocument.PresetDirectory);
        LegacyConfigPath = Path.Combine(configDirectory, "macros.json");
        BackupDirectory = Path.Combine(configDirectory, "backups");
    }

    public string ConfigDirectory { get; }

    public string EngineConfigPath { get; }

    public string PresetDirectory { get; }

    public string LegacyConfigPath { get; }

    public string BackupDirectory { get; }

    // ---------------- 读 ----------------

    public ConfigLoadResult Load()
    {
        Directory.CreateDirectory(ConfigDirectory);

        if (File.Exists(EngineConfigPath))
        {
            try
            {
                return LoadEngineFile();
            }
            catch (Exception ex)
            {
                return new ConfigLoadResult(new PresetDocument(), false, false, -1, EngineConfigPath,
                    "解析 engine.json 失败：" + ex.Message, Array.Empty<string>());
            }
        }

        if (File.Exists(LegacyConfigPath))
        {
            try
            {
                string legacyJson = File.ReadAllText(LegacyConfigPath);
                var legacy = JsonSerializer.Deserialize<LegacyConfig>(legacyJson, ReadOptions);
                PresetDocument document = ConfigMigration.FromLegacyToPresetDocument(legacy, "kmt-engine/migration");
                var legacyWarnings = new List<string>
                {
                    $"已从旧格式 macros.json 迁移（v1→当前 v{PresetDocument.CurrentVersion}）；旧文件不会被改写",
                };
                legacyWarnings.AddRange(PresetNormalizer.Normalize(document));
                return new ConfigLoadResult(document, true, false, 1, LegacyConfigPath, null, legacyWarnings);
            }
            catch (Exception ex)
            {
                return new ConfigLoadResult(new PresetDocument(), false, false, 1, LegacyConfigPath,
                    "解析旧配置 macros.json 失败：" + ex.Message, Array.Empty<string>());
            }
        }

        var empty = new PresetDocument();
        var emptyWarnings = PresetNormalizer.Normalize(empty);
        return new ConfigLoadResult(empty, false, false, -1, null, null, emptyWarnings);
    }

    private ConfigLoadResult LoadEngineFile()
    {
        string json = File.ReadAllText(EngineConfigPath);
        int version = ConfigDocumentReader.ReadVersion(json);
        ConfigVersionVerdict verdict = ConfigVersionPolicy.Check(version, PresetDocument.CurrentVersion);

        if (!ConfigVersionPolicy.IsUsable(verdict))
        {
            // 版本过新/非法：给一个空骨架 + 错误，引擎据此进入只读模式（绝不按"没有宏"处理）。
            return new ConfigLoadResult(new PresetDocument(), false, false, version, EngineConfigPath,
                ConfigVersionPolicy.Describe(verdict, version, PresetDocument.CurrentVersion), Array.Empty<string>());
        }

        // 旧版本（v1/v2/v3 都是单文件聚合）：交给读取器迁移到当前版本，落盘时再拆。
        if (verdict == ConfigVersionVerdict.NeedsMigration)
        {
            ConfigReadResult migrated = ConfigDocumentReader.Read(json, "kmt-engine/migration");
            if (!migrated.IsUsable || migrated.Document is null)
            {
                return new ConfigLoadResult(new PresetDocument(), false, false, version, EngineConfigPath,
                    migrated.Error ?? "配置不可用", migrated.Warnings);
            }

            var upgradeWarnings = new List<string>(migrated.Warnings);
            upgradeWarnings.Add($"落盘时会拆成 {PresetIndexDocument.FileName} 索引 + " +
                                $"{PresetIndexDocument.PresetDirectory}/ 下每个顶层一个文件");
            return new ConfigLoadResult(migrated.Document, false, true, version, EngineConfigPath, null, upgradeWarnings);
        }

        // 当前版本：可能是"索引 + 预设文件"，也可能是人手写/外部工具生成的单文件聚合。
        var warnings = new List<string>();
        PresetDocument document;

        using (JsonDocument parsed = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }))
        {
            if (PresetFileLayout.LooksLikeIndexDocument(parsed.RootElement))
            {
                PresetIndexDocument? index = JsonSerializer.Deserialize<PresetIndexDocument>(json, ReadOptions);
                if (index is null)
                {
                    return new ConfigLoadResult(new PresetDocument(), false, false, version, EngineConfigPath,
                        "索引文件解析为空", warnings);
                }

                document = ReadIndexWithPresetFiles(index, warnings);
            }
            else
            {
                ConfigReadResult read = ConfigDocumentReader.Read(json, "kmt-engine/migration");
                if (!read.IsUsable || read.Document is null)
                {
                    return new ConfigLoadResult(new PresetDocument(), false, false, version, EngineConfigPath,
                        read.Error ?? "配置不可用", read.Warnings);
                }

                document = read.Document;
                warnings.AddRange(read.Warnings);
                if (document.Presets.Count > 0)
                {
                    warnings.Add($"engine.json 里是单文件聚合形态（含 apps）：已按原样读入，" +
                                 $"下次保存会拆成 {PresetIndexDocument.PresetDirectory}/ 下每个顶层一个文件");
                }
            }
        }

        warnings.AddRange(PresetNormalizer.Normalize(document));
        return new ConfigLoadResult(document, false, false, version, EngineConfigPath, null, warnings);
    }

    /// <summary>
    /// 索引 + 各预设文件 → 聚合。缺文件或坏文件**只影响那一个顶层**（其余照常加载），
    /// 并如实给出警告 —— 一个坏文件不该让用户失去全部宏。
    /// </summary>
    private PresetDocument ReadIndexWithPresetFiles(PresetIndexDocument index, List<string> warnings)
    {
        var files = new Dictionary<string, PresetFileDocument>(StringComparer.OrdinalIgnoreCase);
        var resolved = new List<PresetIndexEntry>(index.Presets.Count);

        foreach (PresetIndexEntry entry in index.Presets)
        {
            string relative = string.IsNullOrWhiteSpace(entry.File)
                ? PresetFileLayout.FileNameFor(entry.Id)
                : entry.File.Trim();

            resolved.Add(new PresetIndexEntry { Id = entry.Id, Name = entry.Name, File = relative });

            // 索引是可以被人手改的：file 里写 "../../某文件" 就能把配置目录外面的内容读进来。
            // 这里把路径钉死在配置目录内（超出的直接跳过并警告）。
            string root = Path.GetFullPath(ConfigDirectory) + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(Path.Combine(ConfigDirectory, relative.Replace('/', Path.DirectorySeparatorChar)));

            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add($"顶层「{entry.Name}」的预设文件路径越出了配置目录（{relative}）：已跳过该顶层");
                continue;
            }

            if (!File.Exists(path))
            {
                warnings.Add($"顶层「{entry.Name}」的预设文件不存在（{relative}）：该顶层暂时没有内容，其余顶层照常加载");
                continue;
            }

            try
            {
                PresetFileDocument? file = JsonSerializer.Deserialize<PresetFileDocument>(File.ReadAllText(path), ReadOptions);
                if (file is null)
                {
                    warnings.Add($"顶层「{entry.Name}」的预设文件解析为空（{relative}）：该顶层暂时没有内容");
                    continue;
                }

                files[relative] = file;
            }
            catch (Exception ex)
            {
                warnings.Add($"顶层「{entry.Name}」的预设文件无法解析（{relative}）：{ex.Message}（该顶层暂时没有内容）");
            }
        }

        var resolvedIndex = new PresetIndexDocument
        {
            Version = index.Version,
            Generator = index.Generator,
            Settings = index.Settings ?? new SettingsEntry(),
            Presets = resolved,
        };

        var (document, _) = PresetFileLayout.Merge(resolvedIndex, files);
        return document;
    }

    // ---------------- 写 ----------------

    /// <summary>
    /// 多文件原子写：先全部写成 `.tmp`，成功后再逐个替换；替换阶段任何失败都回滚到写入前的快照。
    /// </summary>
    public void Save(PresetDocument document)
    {
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(PresetDirectory);

        var (index, files) = PresetFileLayout.Split(document);

        // 1) 规划目标文件（索引 + 每个顶层一个预设文件）
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [EngineConfigPath] = JsonSerializer.Serialize(index, PresetDocumentJson.Options),
        };

        foreach (var (relative, file) in files)
        {
            targets[Path.Combine(ConfigDirectory, relative.Replace('/', Path.DirectorySeparatorChar))] =
                JsonSerializer.Serialize(file, PresetDocumentJson.Options);
        }

        // 2) 写临时文件：这一步失败 = 磁盘完全没动过
        var tempFiles = new List<string>(targets.Count);
        try
        {
            foreach (var (path, content) in targets)
            {
                string temp = path + ".tmp";
                File.WriteAllText(temp, content);
                tempFiles.Add(temp);
            }
        }
        catch (Exception ex)
        {
            foreach (string temp in tempFiles) TryDelete(temp);
            throw new IOException("写入临时文件失败，磁盘未被改动：" + ex.Message, ex);
        }

        // 3) 备份（整目录快照）+ 记录被替换/新增的文件，用于回滚
        string snapshot = CreateSnapshot($"save-{DateTime.Now:yyyyMMdd-HHmmss}");
        var replaced = new List<string>();

        try
        {
            foreach (var (path, _) in targets)
            {
                string temp = path + ".tmp";
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(temp, path);
                }

                replaced.Add(path);
            }
        }
        catch (Exception ex)
        {
            Rollback(replaced, snapshot);
            foreach (string temp in tempFiles) TryDelete(temp);
            throw new IOException("替换配置失败，已回滚到写入前的状态：" + ex.Message, ex);
        }

        // 4) 收拾：被替换掉的旧文件快照已在 backups/；不再被引用的预设文件移进备份目录（不硬删）
        MoveOrphansToBackup(files.Keys, snapshot);
        TrimBackups();
    }

    /// <summary>
    /// 把当前配置（索引 + 预设文件，以及旧格式）整体快照进 `backups/`，用于迁移前留底与写入回滚。
    /// 返回快照目录；没有任何可备份内容时返回空串。
    /// </summary>
    public string CreateSnapshot(string tag)
    {
        var sources = new List<string>();
        if (File.Exists(EngineConfigPath)) sources.Add(EngineConfigPath);
        if (File.Exists(LegacyConfigPath)) sources.Add(LegacyConfigPath);
        if (Directory.Exists(PresetDirectory))
        {
            sources.AddRange(Directory.GetFiles(PresetDirectory, "*.json").Where(path => !path.EndsWith(".tmp", StringComparison.Ordinal)));
        }

        if (sources.Count == 0) return "";

        // 同一秒内连续两次保存（界面连点、脚本批量改）会算出同一个目录名，从而互相覆盖 ——
        // 那样"回滚快照"就不是快照了。这里保证目录名唯一。
        string baseName = SafeTag(tag);
        string directory = Path.Combine(BackupDirectory, baseName);
        for (int suffix = 2; Directory.Exists(directory); suffix++)
        {
            directory = Path.Combine(BackupDirectory, $"{baseName}-{suffix}");
        }

        Directory.CreateDirectory(directory);

        foreach (string source in sources)
        {
            string name = Path.GetFileName(source) == PresetIndexDocument.FileName || Path.GetFileName(source) == "macros.json"
                ? Path.GetFileName(source)
                : Path.Combine(PresetIndexDocument.PresetDirectory, Path.GetFileName(source));

            string destination = Path.Combine(directory, name);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }

        return directory;
    }

    /// <summary>迁移前的显式快照（旧调用点沿用这个名字，语义已扩展为"整份配置"）。</summary>
    public string? BackupEngineFile(string tag)
    {
        try
        {
            string snapshot = CreateSnapshot($"engine-{SafeTag(tag)}-{DateTime.Now:yyyyMMdd-HHmmss}");
            TrimBackups();
            return snapshot.Length == 0 ? null : snapshot;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>旧格式文件的快照（macros.json 本身永不被改写）。</summary>
    public string? BackupLegacyFile(string legacyPath)
    {
        try
        {
            if (!File.Exists(legacyPath)) return null;

            Directory.CreateDirectory(BackupDirectory);
            string path = Path.Combine(BackupDirectory, $"macros-v1-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Copy(legacyPath, path, overwrite: false);
            TrimBackups();
            return path;
        }
        catch
        {
            return null;
        }
    }

    private void Rollback(List<string> replaced, string snapshot)
    {
        if (snapshot.Length == 0) return;

        foreach (string path in replaced)
        {
            try
            {
                string name = Path.GetFileName(path);
                string relative = string.Equals(name, PresetIndexDocument.FileName, StringComparison.OrdinalIgnoreCase)
                    ? name
                    : Path.Combine(PresetIndexDocument.PresetDirectory, name);

                string backup = Path.Combine(snapshot, relative);
                if (File.Exists(backup))
                {
                    File.Copy(backup, path, overwrite: true);
                }
                else
                {
                    // 写入前这个文件并不存在（本次是新增）→ 回滚就是把新增的删掉
                    File.Delete(path);
                }
            }
            catch
            {
                // 回滚尽力而为：失败也不能掩盖原始异常
            }
        }
    }

    /// <summary>把不再被引用的预设文件移进备份目录（**不删**：删用户数据是不可逆的）。</summary>
    private void MoveOrphansToBackup(IEnumerable<string> referenced, string snapshot)
    {
        if (!Directory.Exists(PresetDirectory) || snapshot.Length == 0) return;

        var keep = new HashSet<string>(
            referenced.Select(relative => Path.GetFileName(relative)), StringComparer.OrdinalIgnoreCase);

        foreach (string path in Directory.GetFiles(PresetDirectory, "*.json"))
        {
            string name = Path.GetFileName(path);
            if (name.EndsWith(".tmp", StringComparison.Ordinal) || keep.Contains(name)) continue;

            try
            {
                string destination = Path.Combine(snapshot, PresetIndexDocument.PresetDirectory, name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(path, destination, overwrite: true);
            }
            catch
            {
                // 移不动就留着，不影响本次保存
            }
        }
    }

    private void TrimBackups()
    {
        try
        {
            if (!Directory.Exists(BackupDirectory)) return;

            var entries = new List<(string Path, DateTime Time)>();
            foreach (string directory in Directory.GetDirectories(BackupDirectory))
            {
                entries.Add((directory, Directory.GetLastWriteTimeUtc(directory)));
            }

            foreach (string file in Directory.GetFiles(BackupDirectory, "*.json"))
            {
                entries.Add((file, File.GetLastWriteTimeUtc(file)));
            }

            foreach (var (path, _) in entries.OrderByDescending(entry => entry.Time).Skip(MaxBackups))
            {
                try
                {
                    if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
                    else File.Delete(path);
                }
                catch
                {
                    // 清理失败不影响主流程
                }
            }
        }
        catch
        {
            // 同上
        }
    }

    private static string SafeTag(string tag)
    {
        var builder = new System.Text.StringBuilder();
        foreach (char ch in (tag ?? "").Trim())
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        }

        string cleaned = builder.ToString().Trim('_', '.');
        return cleaned.Length == 0 ? "backup" : cleaned;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 删不掉临时文件不影响正确性（下次保存会覆盖）
        }
    }
}
