using WtSynth.Core;

namespace WtSynth.Gui;

internal static class L
{
    internal static string T(string key) => WtSynthLocalization.T(key);
    internal static string F(string key, params object?[] args) => WtSynthLocalization.F(key, args);
}
