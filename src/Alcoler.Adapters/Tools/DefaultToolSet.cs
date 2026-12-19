using Alcoler.Contracts.Models;
using Alcoler.Contracts.Tools;

namespace Alcoler.Adapters.Tools;

public static class DefaultToolSet
{
    public static IReadOnlyList<ITool> Create() =>
    [
        new ReadTool(),
        new VideoReadTool(metadataOnly: true),
        new VideoReadTool(metadataOnly: false),
        new WriteTool(),
        new EditTool(),
        new GlobTool(),
        new GrepTool(),
        new BashTool(),
    ];
}
