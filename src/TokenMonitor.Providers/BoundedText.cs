using System.Text;

namespace TokenMonitor.Providers;

internal static class BoundedText
{
    public const int MaxChars = 1024 * 1024;

    public static async Task<string?> ReadToEndAsync(TextReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var builder = new StringBuilder();
        var buffer = new char[8192];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return builder.ToString();
            }

            if (builder.Length + read > maxChars)
            {
                return null;
            }

            builder.Append(buffer, 0, read);
        }
    }
}
