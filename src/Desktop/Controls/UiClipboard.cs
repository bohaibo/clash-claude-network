using System.Runtime.InteropServices;
using System.Windows;

namespace NetworkManager;

internal static class UiClipboard
{
    internal static bool TrySetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        const int maxRetries = 3;
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (COMException) when (attempt < maxRetries)
            {
                Thread.Sleep(25);
            }
            catch (COMException)
            {
                return false;
            }
        }
        return false;
    }
}
