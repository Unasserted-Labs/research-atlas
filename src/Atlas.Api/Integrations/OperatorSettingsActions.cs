using System.Text.Json;
using Atlas.Api.Providers;
using Atlas.Api.Research;
using Atlas.Api.Settings;

namespace Atlas.Api.Integrations;

public static class OperatorSettingsActions
{
    public static IServiceCollection AddOperatorSettingsActions(this IServiceCollection services)
    {
        services.AddSingleton(new AtlasActionDefinition("settings.get", "Read installation-wide research, memory and context preferences.", typeof(OperatorEmptyArgs), false, false,
            (provider, _, _) => Task.FromResult<object?>(provider.GetRequiredService<GlobalSettingsApplication>().Read())));
        services.AddSingleton(new AtlasActionDefinition("settings.update", "Update global preferences using their expectedVersion. Supply each changed section completely. Existing execution ceilings may be tightened; only the owner can raise or disable them. Saving settings does not resume paused research.", typeof(GlobalSettingsChange), true, false,
            async (provider, args, ct) => await provider.GetRequiredService<GlobalSettingsApplication>().UpdateAsync(Read<GlobalSettingsChange>(args), ct, delegated: true)));
        services.AddSingleton(new AtlasActionDefinition("settings.usage", "Read global call reservations and reported summary activity. Missing token usage is unknown.", typeof(OperatorEmptyArgs), false, false,
            async (provider, _, ct) => await provider.GetRequiredService<GlobalSettingsApplication>().UsageAsync(ct)));
        services.AddSingleton(new AtlasActionDefinition("provider.get", "Read the selected provider/model and connection status. Does not return credentials.", typeof(OperatorEmptyArgs), false, false,
            (provider, _, _) => Task.FromResult<object?>(provider.GetRequiredService<ProviderControl>().Status())));
        services.AddSingleton(new AtlasActionDefinition("provider.models", "Read the connected ChatGPT account's available model list. Contacts the provider without starting research.", typeof(OperatorEmptyArgs), false, false,
            async (provider, _, ct) => await provider.GetRequiredService<ProviderControl>().ModelsAsync(ct)));
        services.AddSingleton(new AtlasActionDefinition("provider.configure", "Select a provider/model using existing configured credentials. This can change the billing provider. Active work must be paused or finished first; Atlas applies the same guards as Settings.", typeof(ProviderConfigurationRequest), true, false,
            async (provider, args, ct) => await provider.GetRequiredService<ProviderControl>().ConfigureAsync(Read<ProviderConfigurationRequest>(args), ct)));
        services.AddSingleton(new AtlasActionDefinition("provider.disconnect", "Disconnect the current ChatGPT session and cancel its in-flight provider calls. Signing in again requires the owner browser.", typeof(OperatorEmptyArgs), true, false,
            async (provider, _, ct) => await provider.GetRequiredService<ProviderControl>().DisconnectAsync(ct)));
        return services;
    }

    private static T Read<T>(JsonElement args) => args.Deserialize<T>(AgentActionApplication.Json)
        ?? throw AtlasProblem.Invalid("Provide the arguments described by this action's schema.");
}
