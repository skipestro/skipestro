using AgentSwarm.Master.Catalog;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master;

/// <summary>Refuses to start with a template that can name no branch. The catalog is checked where it is changed.</summary>
public sealed class MasterOptionsValidator : IValidateOptions<MasterOptions>
{
    public ValidateOptionsResult Validate(string? name, MasterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = CatalogRules.TemplateErrors("Master:BranchTemplate", options.BranchTemplate).ToList();
        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }
}
