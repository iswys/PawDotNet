using Microsoft.Extensions.Logging;

namespace XiaoPaw.Skills;

/// <summary>
/// 扫描 skills 目录，解析每个 SKILL.md 的 YAML frontmatter，加载 <see cref="SkillMetadata"/>。
/// </summary>
public class SkillLoader
{
    private const string SkillFileName = "SKILL.md";

    private readonly string _skillsDir;
    private readonly ILogger<SkillLoader> _logger;

    /// <summary>
    /// 初始化 <see cref="SkillLoader"/>。
    /// </summary>
    /// <param name="skillsDir">skills 根目录的绝对路径（对应 dotnet/skills/）。</param>
    /// <param name="logger">日志记录器。</param>
    public SkillLoader(string skillsDir, ILogger<SkillLoader> logger)
    {
        _skillsDir = skillsDir;
        _logger = logger;
    }

    /// <summary>
    /// 扫描 <see cref="_skillsDir"/> 下所有子目录，解析 SKILL.md frontmatter，
    /// 返回所有成功解析的 <see cref="SkillMetadata"/> 列表。
    /// 无效或缺失 frontmatter 的目录会记录 warning 并跳过，不会导致崩溃。
    /// </summary>
    /// <returns>所有可用 Skill 的元数据列表（只读）。</returns>
    public IReadOnlyList<SkillMetadata> LoadAll()
    {
        if (!Directory.Exists(_skillsDir))
        {
            _logger.LogWarning("Skills 目录不存在: {SkillsDir}", _skillsDir);
            return [];
        }

        var results = new List<SkillMetadata>();

        foreach (var dir in Directory.EnumerateDirectories(_skillsDir))
        {
            var skillMdPath = Path.Combine(dir, SkillFileName);
            if (!File.Exists(skillMdPath))
            {
                _logger.LogWarning("目录 {Dir} 中未找到 SKILL.md，跳过", dir);
                continue;
            }

            string content;
            try
            {
                content = File.ReadAllText(skillMdPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "读取 {Path} 失败，跳过", skillMdPath);
                continue;
            }

            var metadata = ParseFrontmatter(content, dir);
            if (metadata is null)
            {
                _logger.LogWarning("解析 {Path} 的 frontmatter 失败，跳过", skillMdPath);
                continue;
            }

            results.Add(metadata);
        }

        _logger.LogInformation("共加载 {Count} 个 Skill", results.Count);
        return results.AsReadOnly();
    }

    /// <summary>
    /// 解析 SKILL.md 内容中的 YAML frontmatter（<c>---</c> 分隔符之间的内容），
    /// 提取 name、description、type、version 四个字段。
    /// </summary>
    /// <param name="skillMdContent">SKILL.md 文件的完整文本内容。</param>
    /// <param name="skillDir">该 Skill 所在目录的绝对路径。</param>
    /// <returns>
    /// 解析成功时返回 <see cref="SkillMetadata"/>；
    /// frontmatter 缺失或必填字段不完整时返回 <see langword="null"/>。
    /// </returns>
    public SkillMetadata? ParseFrontmatter(string skillMdContent, string skillDir)
    {
        if (string.IsNullOrWhiteSpace(skillMdContent))
            return null;

        // 找到第一个 --- 和第二个 --- 之间的内容
        var lines = skillMdContent.ReplaceLineEndings("\n").Split('\n');

        int firstDash = -1;
        int secondDash = -1;

        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---")
            {
                if (firstDash == -1)
                    firstDash = i;
                else
                {
                    secondDash = i;
                    break;
                }
            }
        }

        if (firstDash == -1 || secondDash == -1 || secondDash <= firstDash + 1)
            return null;

        // 按行解析 key: value 格式
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = firstDash + 1; i < secondDash; i++)
        {
            var line = lines[i];
            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0)
                continue;

            var key = line[..colonIdx].Trim();
            var value = line[(colonIdx + 1)..].Trim();

            // 去掉首尾引号（单引号或双引号）
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') ||
                 (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            if (!string.IsNullOrEmpty(key))
                fields[key] = value;
        }

        // 提取必填字段
        if (!fields.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
            return null;
        if (!fields.TryGetValue("description", out var description) || string.IsNullOrWhiteSpace(description))
            return null;

        fields.TryGetValue("type", out var type);
        fields.TryGetValue("version", out var version);

        return new SkillMetadata(
            Name: name,
            Description: description,
            Type: type ?? string.Empty,
            Version: version ?? string.Empty,
            SkillDir: skillDir);
    }

    /// <summary>
    /// 返回所有可用 Skill 的格式化列表，供 Agent 渐进式披露使用。
    /// 每行格式为 <c>- {name}: {description}</c>。
    /// </summary>
    /// <returns>格式化的 Skill 列表字符串；若无可用 Skill 则返回提示文本。</returns>
    public string GetSkillList()
    {
        var skills = LoadAll();
        if (skills.Count == 0)
            return "（当前没有可用的 Skill）";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("可用 Skill 列表：");
        foreach (var skill in skills)
        {
            sb.AppendLine($"- {skill.Name}: {skill.Description}");
        }
        return sb.ToString().TrimEnd();
    }
}
