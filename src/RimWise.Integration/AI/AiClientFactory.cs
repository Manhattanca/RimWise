namespace RimWise.Integration.AI;

public static class AiClientFactory
{
    public static IAiClient Create(AiSettings settings) => settings.Provider == AiProviderKind.DeepSeekHarness
        ? new DshAcpClient()
        : new AiClient();

    public static bool RequiresApiKey(AiSettings settings) => settings.Provider != AiProviderKind.DeepSeekHarness;
}
