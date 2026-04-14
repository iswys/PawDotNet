namespace XiaoPaw.Agents;

/// <summary>
/// Agent 人设配置，对应 <c>agents.yaml</c> 中的 role/goal/backstory 三要素。
/// </summary>
/// <param name="Role">Agent 的职位/身份，影响 LLM 的回复风格和专业程度。</param>
/// <param name="Goal">Agent 最终要实现的长期目标，指导整个推理循环的方向。</param>
/// <param name="Backstory">背景故事，包含行为规范和工具使用约束。</param>
/// <param name="MaxIter">最大迭代次数，防止无限循环，默认 50。</param>
public record AgentConfig(string Role, string Goal, string Backstory, int MaxIter = 50);
