using System;
using System.Text.RegularExpressions;

namespace PulsarBattery.Models;

internal static partial class ModelName
{
    /// <summary>Releases up to 0.6.1 stored the typing slips of cMouse; the mouse behind such a name is still the same one.</summary>
    public static string Correct(string stored) =>
        WrongSpace().Replace(stored, " ")
            .Replace("Edtion", "Edition", StringComparison.Ordinal)
            .Replace("Crazylight", "CrazyLight", StringComparison.Ordinal);

    [GeneratedRegex(@" {2,}|(?<=\w)(?=\()|(?<=CrazyLight)(?=The )")]
    private static partial Regex WrongSpace();
}
