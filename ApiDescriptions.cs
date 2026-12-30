using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing.Patterns;

namespace DynamicHttp;

/// <summary>
/// The mapped delegate only takes HttpContext, so ApiExplorer (and therefore OpenAPI) cannot see the
/// service method's parameters. This provider describes them from the discovery metadata.
/// </summary>
internal sealed class DynamicHttpApiDescriptionProvider : IApiDescriptionProvider
{
    private static readonly EmptyModelMetadataProvider Metadata = new();

    // After the framework's EndpointMetadataApiDescriptionProvider (-1100).
    public int Order => -1000;

    public void OnProvidersExecuting(ApiDescriptionProviderContext context)
    {
        foreach (ApiDescription api in context.Results)
        {
            EndpointDefinition? definition = api.ActionDescriptor.EndpointMetadata?
                .OfType<EndpointDefinition>().LastOrDefault();

            if (definition is null)
            {
                continue;
            }

            RoutePattern? routePattern = definition.Parameters.Any(p => p.Kind == BindingKind.Route)
                ? RoutePatternFactory.Parse(definition.Route)
                : null;

            foreach (ParameterDefinition parameter in definition.Parameters)
            {
                BindingSource? source = parameter.Kind switch
                {
                    BindingKind.Route => BindingSource.Path,
                    BindingKind.Query => BindingSource.Query,
                    BindingKind.Header => BindingSource.Header,
                    BindingKind.Body => BindingSource.Body,
                    _ => null
                };

                if (source is null)
                {
                    continue;
                }

                // A route template already produced a placeholder entry for path parameters.
                foreach (ApiParameterDescription stale in api.ParameterDescriptions
                    .Where(x => string.Equals(x.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))
                    .ToArray())
                {
                    api.ParameterDescriptions.Remove(stale);
                }

                api.ParameterDescriptions.Add(new ApiParameterDescription
                {
                    Name = parameter.Name,
                    Source = source,
                    Type = parameter.ParameterType,
                    ModelMetadata = Metadata.GetMetadataForType(parameter.ParameterType),
                    IsRequired = IsRequired(parameter, routePattern),
                    DefaultValue = parameter.Parameter.HasDefaultValue ? parameter.Parameter.DefaultValue : null
                });

                if (parameter.Kind == BindingKind.Body && api.SupportedRequestFormats.Count == 0)
                {
                    api.SupportedRequestFormats.Add(new ApiRequestFormat { MediaType = "application/json" });
                }
            }
        }
    }

    public void OnProvidersExecuted(ApiDescriptionProviderContext context) { }

    private static bool IsRequired(ParameterDefinition parameter, RoutePattern? routePattern)
    {
        if (parameter.Kind == BindingKind.Body)
        {
            // BindBodyAsync requires a JSON body for every body parameter. Nullability only
            // permits an explicit JSON null, not an omitted body.
            return true;
        }

        if (parameter.Kind is BindingKind.Query or BindingKind.Header &&
            DynamicHttpBinding.TryGetCollectionElementType(parameter.ParameterType, out _))
        {
            // A missing collection binds as an empty collection.
            return false;
        }

        if (parameter.IsNullable || parameter.Parameter.HasDefaultValue)
        {
            return false;
        }

        return !(parameter.Kind == BindingKind.Route &&
            routePattern?.Parameters.FirstOrDefault(part =>
                string.Equals(part.Name, parameter.Name, StringComparison.OrdinalIgnoreCase))?.Default is not null);
    }
}
