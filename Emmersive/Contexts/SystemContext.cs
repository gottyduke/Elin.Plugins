using Emmersive.API.Services;
using Emmersive.Helper;

namespace Emmersive.Contexts;

public class SystemContext(string promptKey = "Emmersive/SystemPrompt.txt") : ContextProviderBase
{
    public override string Name => "system_prompt";

    public override object Build()
    {
        var resource = ResourceFetch.GetActiveResource(promptKey);
        if (!resource.IsWhiteSpaceOrNull) {
            return resource;
        }

        resource = ResourceFetch.GetBuiltinResource(promptKey);
        ResourceFetch.SetActiveResource(promptKey, resource);

        return resource;
    }
}