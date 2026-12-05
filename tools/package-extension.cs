#:project ../src/Haul.Core/Haul.Core.csproj
// Builds the browser extension's store packages into artifacts\store:
//   dotnet run tools\package-extension.cs
// haul-extension-<version>-chromium.zip goes to the Edge Add-ons store and the Chrome Web Store,
// haul-extension-<version>-firefox.zip to Firefox Add-ons. See store\README.md for the rest.
using System.Text.Json;
using Haul.Core.Browser;

var root = Path.GetFullPath(Path.Combine(AppContext.GetData("EntryPointFileDirectoryPath") as string ?? ".", ".."));
var version = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "browser-extension", "manifest.json"))).RootElement.GetProperty("version").GetString();
var output = Path.Combine(root, "artifacts", "store");
foreach (var (family, name) in new[] { (BrowserFamily.Chromium, "chromium"), (BrowserFamily.Firefox, "firefox") })
{
    var zip = Path.Combine(output, $"haul-extension-{version}-{name}.zip");
    BrowserExtension.WriteStorePackage(zip, family);
    Console.WriteLine($"{zip} ({new FileInfo(zip).Length / 1024} KB)");
}
