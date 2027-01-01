using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Avalonia.Controls;
using StrataTheme.Controls;
using Xunit;

namespace Lumi.Mobile.Tests;

/// <summary>
/// .NET's WebAssembly compiler leaves a method's frame on its list when the method has a try region, which a foreach is
/// too, and returns from a block that only later code jumps to, as a "yield return" at the top of a loop does. The next
/// garbage collection in that method then follows the list in a circle and the page hangs for good. Only the published
/// web app is compiled that way, so no other test can notice.
/// </summary>
public class WebAssemblyReturnTests
{
    private static readonly Dictionary<short, OpCode> Instructions = typeof(OpCodes).GetFields()
        .Select(field => field.GetValue(null)).OfType<OpCode>().ToDictionary(instruction => instruction.Value);

    [Fact]
    public void NoMethodOfTheWebAppHangsTheNextGarbageCollection()
    {
        Assert.Contains($"<{nameof(YieldsAtTheTopOfALoop)}>", Assert.Single(MethodsLeavingTheirFrame(typeof(WebAssemblyReturnTests).Assembly)));

        var shipped = ShippedWith(typeof(App).Assembly);
        Assert.Contains(typeof(StrataCodeBlock).Assembly, shipped);
        Assert.Contains(typeof(Control).Assembly, shipped);
        Assert.Empty(shipped.SelectMany(MethodsLeavingTheirFrame));
    }

    // The shape in question. Only here to show that the search finds it.
    private static IEnumerable<int> YieldsAtTheTopOfALoop(int end, IEnumerable<int> steps)
    {
        for (var at = 0; at < end;)
        {
            yield return at;
            foreach (var step in steps)
                at += step;
        }
    }

    private static HashSet<Assembly> ShippedWith(Assembly app)
    {
        var found = new HashSet<Assembly>();
        var open = new Queue<Assembly>([app]);
        while (open.TryDequeue(out var assembly))
        {
            if (Path.GetDirectoryName(assembly.Location) + Path.DirectorySeparatorChar != AppContext.BaseDirectory || !found.Add(assembly))
                continue;
            foreach (var reference in assembly.GetReferencedAssemblies())
                open.Enqueue(Assembly.Load(reference));
        }
        return found;
    }

    private static IEnumerable<string> MethodsLeavingTheirFrame(Assembly assembly)
    {
        using var file = new PEReader(File.OpenRead(assembly.Location));
        var metadata = file.GetMetadataReader();
        var found = new List<string>();
        foreach (var method in metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).Where(method => method.RelativeVirtualAddress != 0))
        {
            var body = file.GetMethodBody(method.RelativeVirtualAddress);
            if (body.ExceptionRegions.Length > 0 && ReturnsWhereOnlyLaterCodeJumpsTo(body.GetILContent()))
                found.Add($"{assembly.GetName().Name}: {metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name)}.{metadata.GetString(method.Name)}");
        }
        return found;
    }

    private static bool ReturnsWhereOnlyLaterCodeJumpsTo(ImmutableArray<byte> code)
    {
        var bytes = code.ToArray();
        var jumps = new List<(int From, int To)>();
        var cutOff = new HashSet<int>(); // where nothing arrives from the instruction above
        var starts = new SortedSet<int> { 0 };
        var returns = new List<int>();
        for (int at = 0, next; at < bytes.Length; at = next)
        {
            var instruction = Instructions[bytes[at] == 0xfe ? unchecked((short)(0xfe00 | bytes[at + 1])) : bytes[at]];
            var operand = at + instruction.Size;
            next = operand + instruction.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(bytes, operand),
                _ => 4,
            };
            var targets = instruction.OperandType switch
            {
                OperandType.ShortInlineBrTarget => [(sbyte)bytes[operand]],
                OperandType.InlineBrTarget => [BitConverter.ToInt32(bytes, operand)],
                OperandType.InlineSwitch => Enumerable.Range(1, BitConverter.ToInt32(bytes, operand)).Select(i => BitConverter.ToInt32(bytes, operand + 4 * i)),
                _ => Enumerable.Empty<int>(),
            };
            foreach (var target in targets)
                jumps.Add((at, next + target));
            if (instruction.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
                cutOff.Add(next);
            if (instruction.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw or FlowControl.Cond_Branch)
                starts.Add(next);
            if (instruction == OpCodes.Ret)
                returns.Add(at);
        }
        starts.UnionWith(jumps.Select(jump => jump.To));

        return returns.Select(at => starts.GetViewBetween(0, at).Max).Any(start => cutOff.Contains(start)
            && jumps.Any(jump => jump.To == start) && !jumps.Any(jump => jump.To == start && jump.From < start));
    }
}
