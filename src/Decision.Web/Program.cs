using Decision.Web;

if (args.Length > 0 && args[0] == DesktopHost.Flag)
{
    return await DesktopHost.RunAsync(args[1..]);
}

var app = DecisionWebApp.Create(args);

app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine();
    foreach (var url in app.Urls.Count > 0 ? app.Urls : ["http://localhost:5000"])
    {
        Console.WriteLine($"Decision Studio Web GUI: {url}");
    }
    Console.WriteLine();
});

app.Run();
return 0;

public partial class Program;