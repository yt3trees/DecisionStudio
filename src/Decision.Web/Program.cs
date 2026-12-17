using Decision.Web;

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

public partial class Program;