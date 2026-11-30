namespace OpenStreamMS.Core.Helpers;

internal static class ServiceImagePath
{
    private const string RunArgument = " --run";

    internal static string Command(string executable) => $"\"{executable}\"{RunArgument}";

    internal static bool Matches(string registered, string executable) =>
        string.Equals(registered, Command(executable), StringComparison.OrdinalIgnoreCase);

    internal static bool CanUpgrade(string registered, string executable) =>
        Matches(registered, executable) ||
        string.Equals(registered, executable + RunArgument, StringComparison.OrdinalIgnoreCase);
}
