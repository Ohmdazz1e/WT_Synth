using WtSynth.Core;

namespace WtSynth.Cli;

internal static class L
{
    public static string T(string key) => WtSynthLocalization.T(key);
    public static string F(string key, params object?[] args) => WtSynthLocalization.F(key, args);
}
