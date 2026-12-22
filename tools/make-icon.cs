// Regenerates src/MidiControl.App/AppIcon.ico (the exe / shortcut / installer icon) from TrayIconRenderer.
// Run from the repo root:  dotnet run tools/make-icon.cs
#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property OutputType=Exe
#:property PublishAot=false
#:property PublishTrimmed=false
#:project ../src/MidiControl.App/MidiControl.App.csproj

using System;
using System.IO;
using System.Threading;
using MidiControl.App.Services;

var path = Path.GetFullPath(Path.Combine("src", "MidiControl.App", "AppIcon.ico"));
Exception? error = null;
var thread = new Thread(() =>
{
    try
    {
        File.WriteAllBytes(path, TrayIconRenderer.CreateIcoFile(TrayIconState.Normal, 16, 20, 24, 32, 40, 48, 64, 256));
    }
    catch (Exception ex)
    {
        error = ex;
    }
});
thread.SetApartmentState(ApartmentState.STA); // WPF rendering needs STA
thread.Start();
thread.Join();
if (error is not null)
{
    Console.Error.WriteLine(error);
    return 1;
}

Console.WriteLine($"Wrote {path}");
return 0;
