using System.IO;
using System.Text.RegularExpressions;
using Wpf.Ui.Controls;
using Xunit;

namespace S7Relay.Tests;

public class XamlValidationTests
{
    [Fact]
    public void AllXamlSymbolIcons_MustBeValidSymbolRegularValues()
    {
        var projectDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "S7Relay"));
        Assert.True(Directory.Exists(projectDir), $"Project dir not found: {projectDir}");

        var validNames = Enum.GetNames<SymbolRegular>().ToHashSet(StringComparer.Ordinal);
        var xamlFiles = Directory.GetFiles(projectDir, "*.xaml", SearchOption.AllDirectories);

        var invalid = new List<string>();
        foreach (var file in xamlFiles)
        {
            var content = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(content, @"(?:SymbolIcon\s+|Symbol="")([A-Za-z0-9_]+)"))
            {
                var symbol = m.Groups[1].Value;
                if (symbol == "Symbol") continue;
                if (!validNames.Contains(symbol))
                {
                    invalid.Add($"{Path.GetFileName(file)}: {symbol}");
                }
            }
        }

        Assert.True(invalid.Count == 0, "Invalid SymbolRegular names:\n" + string.Join("\n", invalid));
    }
}
