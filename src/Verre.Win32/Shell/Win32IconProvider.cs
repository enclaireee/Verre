using Verre.Core.Contracts;

namespace Verre.Win32.Shell;

public sealed class Win32IconProvider : IIconProvider
{
    public byte[]? GetAppIconPng(string? executablePath, nint windowHandle = 0) =>
        ExecutableIconExtractor.TryExtractIconPng(executablePath, windowHandle);
}
