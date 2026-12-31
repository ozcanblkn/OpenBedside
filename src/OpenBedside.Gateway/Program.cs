using OpenBedside.Gateway;
using OpenBedside.Gateway.Api;
using OpenBedside.Gateway.Hosting;
using OpenBedside.ServiceDefaults;

// Clinical text and HL7 use "." as the decimal separator whatever the server locale is.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

var builder = WebApplication.CreateBuilder(args);

// Runs as a console app, a Windows Service (sc.exe create …) or a systemd unit (Type=notify) — same binary.
builder.Host.UseWindowsService(o => o.ServiceName = "OpenBedside Gateway");
builder.Host.UseSystemd();

builder.AddServiceDefaults("openbedside-gateway");
builder.Services.AddOpenBedsideGateway(builder.Configuration);

var app = builder.Build();

app.UseSecurityHeaders();
app.UseAuthentication();
app.UseAuthorization();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapHub<MonitorHub>("/hubs/monitor");

var api = app.MapGroup("/api");
api.MapAuth();
api.MapWardApi();
api.MapClinicalApi();
api.MapInterfaceApi();
app.MapOperations();
app.MapDefaultEndpoints();
app.MapFhirApi();

app.Run();

/// <summary>Exposed for WebApplicationFactory integration tests.</summary>
public partial class Program;
