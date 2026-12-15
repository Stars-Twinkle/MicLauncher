// 仓库自带的兜底实现：当构建时没有注入密钥（没有运行 tools/gen-secrets.ps1）时使用。
// 由 MicLauncher.csproj 按"是否存在真正的生成文件"二选一编译：
//   - 有 Services/CurseForgeCredentials.Generated.cs  -> 用注入的密钥
//   - 没有（新克隆仓库 / 没有 key 的机器）          -> 用本文件，Encoded 为空，项目仍可编译
namespace MicLauncher.Services;

internal static partial class CurseForgeCredentials
{
    private const string Encoded = "";
}
