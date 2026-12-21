using Travel.Api;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddTravelApi(builder.Configuration, builder.Environment);
builder.Services.AddMcp();
var app = builder.Build();
app.UseTravelApi();
app.MapMcp();
app.Run();

public partial class Program { }
