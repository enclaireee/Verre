namespace Cove.Core.Contracts;

public interface IIconProvider
{
    byte[]? GetAppIconPng(string? executablePath, nint windowHandle = 0);
}
