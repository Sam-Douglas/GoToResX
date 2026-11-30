var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents();
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

var app = builder.Build();

app.UseAntiforgery();
app.MapRazorComponents<GoToResX.Sandbox.App>();

app.Run();
