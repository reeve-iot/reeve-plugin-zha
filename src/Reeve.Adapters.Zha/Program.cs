using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.Zha;

var builder = Host.CreateApplicationBuilder(args);
var configuration = builder.Configuration;

var options = new ZhaAdapterOptions();
configuration.GetSection("Zha").Bind(options);
options.GatewayUrl = configuration[WorkloadSessionOptions.EnvVars.GatewayUrl] ?? options.GatewayUrl;
options.WorkloadToken = configuration[WorkloadSessionOptions.EnvVars.WorkloadToken] ?? options.WorkloadToken;
options.SpecHash = configuration[WorkloadSessionOptions.EnvVars.SpecHash] ?? options.SpecHash;
options.InstanceId = configuration[WorkloadSessionOptions.EnvVars.InstanceId] ?? options.InstanceId;
options.AppVersion = configuration[WorkloadSessionOptions.EnvVars.AppVersion] ?? options.AppVersion;
options.ApiSchema = configuration[WorkloadSessionOptions.EnvVars.ApiSchema] ?? options.ApiSchema;

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IRadioProcessFactory, RadioProcessFactory>();
builder.Services.AddSingleton<RadioLink>();
builder.Services.AddSingleton<IRadio>(services => services.GetRequiredService<RadioLink>());
builder.Services.AddSingleton<TraitStore>();
builder.Services.AddSingleton<ZigbeeNetwork>();
builder.Services.AddHostedService<SessionBridge>();

await builder.Build().RunAsync();
