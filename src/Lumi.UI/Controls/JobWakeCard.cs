using Avalonia.Controls.Primitives;

namespace Lumi.Views.Controls;

/// <summary>
/// What woke the chat without the user, at the top of the turn it started: the job, why it ran and what its script said,
/// folding open to its instructions and output. It shows the <see cref="Lumi.UI.IJobWake"/> it is bound to; how it looks
/// in each state is its theme, in MessageParts.
/// </summary>
public sealed class JobWakeCard : TemplatedControl;
