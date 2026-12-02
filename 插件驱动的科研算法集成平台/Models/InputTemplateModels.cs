using System.Text.Json.Nodes;
using 插件驱动的科研算法集成平台.Services;

namespace 插件驱动的科研算法集成平台.Models;

/// <summary>
/// 输入模板要求基座弹哪种选择器。
/// 只影响“怎么选路径”，不代表基座具备该格式的解析能力。
/// </summary>
public enum InputSelection
{
    /// <summary>选择一个文件。</summary>
    File,
    /// <summary>选择一个目录。</summary>
    Folder
}

/// <summary>
/// 数据输入模板定义。模板只描述“这个输入接受什么”，不承诺解析：
/// 除 builtin.tabular 由基座实际读表外，其余模板目前只按扩展名做声明与选择，
/// 真正的解析由插件自己在 algorithm.py 里完成。
/// </summary>
public sealed class InputTemplateDefinition
{
    /// <summary>模板唯一标识，形如 builtin.tabular。第三方模板建议用 提供方.名称。</summary>
    public required string TemplateId { get; init; }
    /// <summary>显示名，例如「表格数据」。</summary>
    public required string Name { get; init; }
    /// <summary>模板版本，供插件声明自己依赖的口径。</summary>
    public string Version { get; init; } = "1.0.0";
    /// <summary>一句话说明这个模板接受什么、不做什么。</summary>
    public string Description { get; init; } = "";
    /// <summary>声明的扩展名（含点号），用于文件选择框过滤和校验提示。</summary>
    public IReadOnlyList<string> SupportedExtensions { get; init; } = Array.Empty<string>();
    /// <summary>
    /// 模板的配置约定（纯声明）。基座不会据此自动解析文件，
    /// 只把它写入 manifest 供界面提示与插件自查。
    /// </summary>
    public JsonObject ConfigurationSchema { get; init; } = new();
    /// <summary>模板提供方。内置模板固定为 builtin。</summary>
    public string TemplateProvider { get; init; } = InputTemplateRegistry.BuiltinProviderId;
    /// <summary>选择器类型：文件或目录。</summary>
    public InputSelection Selection { get; init; } = InputSelection.File;
    /// <summary>
    /// 该模板是否向基座提供表结构（列名），从而支持“目标列 + 特征列”选择。
    /// 目前只有 builtin.tabular 为 true。
    /// </summary>
    public bool SupportsFields { get; init; }
    /// <summary>基座是否真的会解析该格式。除表格外一律 false，避免夸大能力。</summary>
    public bool ParsedByBase { get; init; }
}

/// <summary>
/// 第三方输入模板的扩展点。实现本接口并注册到 InputTemplateRegistry 即可新增模板，
/// 不需要修改基座代码。
/// </summary>
public interface IInputTemplateProvider
{
    /// <summary>提供方标识，例如 builtin 或你自己的组织名。</summary>
    string ProviderId { get; }
    /// <summary>返回该提供方声明的全部模板。</summary>
    IReadOnlyList<InputTemplateDefinition> GetTemplates();
}
