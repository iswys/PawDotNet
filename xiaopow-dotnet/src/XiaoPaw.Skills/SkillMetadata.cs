namespace XiaoPaw.Skills;

/// <summary>
/// 表示从 SKILL.md frontmatter 解析出的 Skill 元数据。
/// </summary>
/// <param name="Name">Skill 唯一标识名称（如 baidu_search）。</param>
/// <param name="Description">Skill 功能描述，供 Agent 渐进式披露使用。</param>
/// <param name="Type">Skill 类型（task 或 reference）。</param>
/// <param name="Version">Skill 版本号。</param>
/// <param name="SkillDir">Skill 所在目录的绝对路径。</param>
public record SkillMetadata(
    string Name,
    string Description,
    string Type,
    string Version,
    string SkillDir);
