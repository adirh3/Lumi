using Lumi.Services;

namespace Lumi.Features;

internal static class BuiltInStrategies
{
    internal static readonly ChatStrategyDefinition[] All =
    [
        Factory.FactoryService.Definition,
    ];
}
