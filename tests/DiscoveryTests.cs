using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using DynamicHttp.Tests.Fixtures;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Xunit;

namespace DynamicHttp.Tests;

public sealed class DiscoveryTests
{
    [Fact]
    public void Discovers_and_compiles_endpoint()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(TestService).Assembly]);
        var endpoint = Assert.Single(endpoints, x => x.ServiceType == typeof(TestService));

        Assert.Equal("/api/test/{id}", endpoint.Route);
        Assert.Equal("GET", endpoint.HttpMethod);
        Assert.NotNull(endpoint.Invoker);
    }

    [Fact]
    public void Catch_all_route_parameter_binds_to_route_name_without_star()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(CatchAllService).Assembly]);
        var endpoint = Assert.Single(endpoints, x => x.ServiceType == typeof(CatchAllService));

        Assert.Equal("/api/catch/{*path}", endpoint.Route);
        Assert.NotNull(endpoint.Invoker);
    }

    [Fact]
    public void Class_allow_anonymous_with_method_authorize_throws()
    {
        var method = typeof(AnonymousClassAuthorizeMethod).GetMethod(nameof(AnonymousClassAuthorizeMethod.Get))!;

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateAuthorization(typeof(AnonymousClassAuthorizeMethod), method));
    }

    [Fact]
    public void Authorize_and_allow_anonymous_on_same_method_throws()
    {
        var method = typeof(AuthorizeAndAnonymousMethod).GetMethod(nameof(AuthorizeAndAnonymousMethod.Get))!;

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateAuthorization(typeof(AuthorizeAndAnonymousMethod), method));
    }

    [Fact]
    public void Authorize_and_allow_anonymous_on_same_class_throws()
    {
        var method = typeof(AuthorizedAndAnonymousClass).GetMethod(nameof(AuthorizedAndAnonymousClass.Get))!;

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateAuthorization(typeof(AuthorizedAndAnonymousClass), method));
    }

    [Fact]
    public void Class_authorize_with_method_allow_anonymous_is_allowed()
    {
        var method = typeof(AuthorizedClassAnonymousMethod).GetMethod(nameof(AuthorizedClassAnonymousMethod.Get))!;

        DynamicHttpDiscovery.ValidateAuthorization(typeof(AuthorizedClassAnonymousMethod), method);
    }

    [Fact]
    public void Plain_authorization_is_allowed()
    {
        var method = typeof(AuthorizedClass).GetMethod(nameof(AuthorizedClass.Get))!;

        DynamicHttpDiscovery.ValidateAuthorization(typeof(AuthorizedClass), method);
    }

    [Fact]
    public void By_ref_parameter_throws_configuration_error()
    {
        // The bad service lives in a dedicated fixture assembly so scanning it cannot
        // affect any other test that builds over the main test assembly.
        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.Build([typeof(RefParameterService).Assembly]));

        Assert.Contains("ref", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Method_with_multiple_http_attributes_throws()
    {
        var method = typeof(MultipleHttpMethods).GetMethod(nameof(MultipleHttpMethods.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.GetHttpAttribute(typeof(MultipleHttpMethods), method));

        Assert.Contains("only one HTTP method attribute", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Static_endpoint_method_throws()
    {
        var method = typeof(StaticEndpoint).GetMethod(nameof(StaticEndpoint.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateEndpointMethod(typeof(StaticEndpoint), method));

        Assert.Contains("static", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Generic_endpoint_method_throws()
    {
        var method = typeof(GenericEndpoint).GetMethod(nameof(GenericEndpoint.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateEndpointMethod(typeof(GenericEndpoint), method));

        Assert.Contains("Generic", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parameter_with_multiple_binding_attributes_throws()
    {
        var method = typeof(MultipleBindingAttributes).GetMethod(nameof(MultipleBindingAttributes.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(MultipleBindingAttributes), method));

        Assert.Contains("multiple binding attributes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Route_parameter_not_in_template_throws()
    {
        var method = typeof(BadRouteParameter).GetMethod(nameof(BadRouteParameter.Get))!;
        var parameters = DynamicHttpDiscovery.BuildParameters(typeof(BadRouteParameter), method);

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateParameters("/api/bad", parameters, typeof(BadRouteParameter), method));

        Assert.Contains("no parameter named 'id'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Multiple_body_parameters_throw()
    {
        var method = typeof(MultipleBodies).GetMethod(nameof(MultipleBodies.Get))!;
        var parameters = DynamicHttpDiscovery.BuildParameters(typeof(MultipleBodies), method);

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateParameters("/api/bodies", parameters, typeof(MultipleBodies), method));

        Assert.Contains("at most one body parameter", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Open_generic_service_throws()
    {
        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateServiceType(typeof(GenericService<>)));

        Assert.Contains("generic", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ambiguous_route_templates_conflict()
    {
        EndpointDefinition[] endpoints =
        [
            CreateEndpoint("/api/{id}"),
            CreateEndpoint("/api/{name}")
        ];

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateConflicts(endpoints));

        Assert.Contains("/api/{id}", exception.Message, StringComparison.Ordinal);
        Assert.Contains("/api/{name}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constrained_and_unconstrained_overlapping_routes_conflict()
    {
        // An unconstrained parameter matches everything the constrained one matches, and route
        // precedence would send /api/42 to the constrained endpoint. Fail closed instead of
        // allowing one route to shadow the other route's authorization metadata.
        EndpointDefinition[] endpoints =
        [
            CreateEndpoint("/api/{id}"),
            CreateEndpoint("/api/{id:int}")
        ];

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateConflicts(endpoints));
    }

    [Fact]
    public void Catch_all_and_parameter_routes_conflict()
    {
        EndpointDefinition[] endpoints =
        [
            CreateEndpoint("/api/{id}"),
            CreateEndpoint("/api/{*path}")
        ];

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateConflicts(endpoints));
    }

    [Fact]
    public void Optional_and_constrained_route_parameters_are_accepted()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(RouteTemplateService).Assembly]);

        Assert.Contains(endpoints, x => x.Route == "/api/templates/optional/{id?}");
        Assert.Contains(endpoints, x => x.Route == "/api/templates/constrained/{id:int}");
    }

    [Fact]
    public void Framework_authorize_attribute_is_collected()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(DiscoveryTests).Assembly]);
        var serviceEndpoints = endpoints
            .Where(x => x.ServiceType == typeof(FrameworkAuthorizedService))
            .ToArray();

        Assert.Equal(2, serviceEndpoints.Length);
        Assert.All(serviceEndpoints, endpoint =>
        {
            var authorization = Assert.Single(endpoint.Authorization);
            Assert.Equal("read", authorization.Policy);
            Assert.Equal(TestScheme, authorization.AuthenticationSchemes);
        });
    }

    [Fact]
    public void Framework_allow_anonymous_overrides_class_authorize()
    {
        var method = typeof(FrameworkAuthorizedService)
            .GetMethod(nameof(FrameworkAuthorizedService.Public))!;

        DynamicHttpDiscovery.ValidateAuthorization(typeof(FrameworkAuthorizedService), method);
    }

    [Fact]
    public void Framework_authorize_and_allow_anonymous_on_same_method_throws()
    {
        var method = typeof(FrameworkAuthorizeAndAnonymous)
            .GetMethod(nameof(FrameworkAuthorizeAndAnonymous.Get))!;

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateAuthorization(typeof(FrameworkAuthorizeAndAnonymous), method));
    }

    [Fact]
    public void Mvc_binding_attribute_throws_configuration_error()
    {
        var method = typeof(MvcBindingService)
            .GetMethod(nameof(MvcBindingService.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(MvcBindingService), method));

        Assert.Contains("framework binding attribute", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_body_model_property_throws_configuration_error()
    {
        var method = typeof(BindNeverBodyService)
            .GetMethod(nameof(BindNeverBodyService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverBodyService), method));

        Assert.Contains("BindNever", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_nested_collection_property_throws_configuration_error()
    {
        var method = typeof(BindNeverCollectionService)
            .GetMethod(nameof(BindNeverCollectionService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverCollectionService), method));

        Assert.Contains("Items[].Secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_parameter_throws_configuration_error()
    {
        var method = typeof(BindNeverParameterService)
            .GetMethod(nameof(BindNeverParameterService.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverParameterService), method));

        Assert.Contains("BindNever", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Antiforgery_attribute_is_reflected_in_endpoint_definition()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(DiscoveryTests).Assembly]);
        var endpoint = Assert.Single(endpoints, x => x.ServiceType == typeof(AntiforgeryService));

        Assert.True(endpoint.RequireAntiforgery);
    }

    [Fact]
    public void Parameter_without_nullable_annotations_is_required()
    {
        var method = typeof(NullabilityDisabledService)
            .GetMethod(nameof(NullabilityDisabledService.Get))!;

        var parameter = Assert.Single(DynamicHttpDiscovery.BuildParameters(typeof(NullabilityDisabledService), method));

        Assert.False(parameter.IsNullable);
    }

    [Fact]
    public void Parameter_validation_attributes_are_collected()
    {
        var method = typeof(ValidatedParameterService)
            .GetMethod(nameof(ValidatedParameterService.Get))!;

        var parameter = Assert.Single(
            DynamicHttpDiscovery.BuildParameters(typeof(ValidatedParameterService), method));

        Assert.Single(parameter.ValidationAttributes);
    }

    [Theory]
    [InlineData("/api/{id}", "/api/{id?}")]
    [InlineData("/api/{id}", "/api/{id=5}")]
    [InlineData("/api/{id:int}", "/api/{id:min(1)}")]
    public void Same_precedence_overlapping_routes_conflict(string left, string right)
    {
        EndpointDefinition[] endpoints =
        [
            CreateEndpoint(left),
            CreateEndpoint(right)
        ];

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateConflicts(endpoints));
    }

    [Fact]
    public void Disjoint_constraints_are_not_treated_as_conflicts()
    {
        EndpointDefinition[] endpoints =
        [
            CreateEndpoint("/api/{id:bool}"),
            CreateEndpoint("/api/{id:int}")
        ];

        DynamicHttpDiscovery.ValidateConflicts(endpoints);
    }

    [Fact]
    public void Malformed_route_throws_configuration_error()
    {
        var method = typeof(DiscoveryTests).GetMethod(nameof(ToString))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateParameters("/api/{id", [], typeof(DiscoveryTests), method));

        Assert.Contains("not valid", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "/api")]
    [InlineData("/api", null)]
    public void Null_route_text_throws_configuration_error(string? prefix, string? template)
    {
        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.CombineRoutes(prefix, template));
    }

    [Fact]
    public void Async_void_endpoint_method_throws()
    {
        var method = typeof(AsyncVoidEndpoint).GetMethod(nameof(AsyncVoidEndpoint.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateEndpointMethod(typeof(AsyncVoidEndpoint), method));

        Assert.Contains("async void", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void As_parameters_binding_attribute_is_rejected()
    {
        var method = typeof(AsParametersBindingService)
            .GetMethod(nameof(AsParametersBindingService.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(AsParametersBindingService), method));

        Assert.Contains("framework binding attribute", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Keyed_services_binding_attribute_is_rejected()
    {
        var method = typeof(KeyedServicesBindingService)
            .GetMethod(nameof(KeyedServicesBindingService.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(KeyedServicesBindingService), method));

        Assert.Contains("framework binding attribute", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Custom_http_method_attribute_is_supported()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(DiscoveryTests).Assembly]);
        var endpoint = Assert.Single(endpoints, x => x.ServiceType == typeof(CustomVerbService));

        Assert.Equal("PROPFIND", endpoint.HttpMethod);
    }

    [Fact]
    public void Empty_custom_http_method_throws()
    {
        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.GetVerb(new HttpEmptyMethodAttribute()));

        Assert.Contains("empty HTTP method", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Duplicate_produces_response_metadata_is_collapsed()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(DiscoveryTests).Assembly]);
        var endpoint = Assert.Single(endpoints, x => x.ServiceType == typeof(DuplicateProducesService));

        Assert.Single(endpoint.Responses);
    }

    [Fact]
    public void BindNever_on_root_collection_element_throws_configuration_error()
    {
        var method = typeof(BindNeverRootCollectionService)
            .GetMethod(nameof(BindNeverRootCollectionService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverRootCollectionService), method));

        Assert.Contains("BindNever", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_root_array_element_throws_configuration_error()
    {
        var method = typeof(BindNeverRootArrayService)
            .GetMethod(nameof(BindNeverRootArrayService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverRootArrayService), method));

        Assert.Contains("Secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_body_model_type_throws_configuration_error()
    {
        var method = typeof(BindNeverTypeModelService)
            .GetMethod(nameof(BindNeverTypeModelService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverTypeModelService), method));

        Assert.Contains("BindNever", exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(BindNeverTypeModel), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_nested_body_model_type_throws_configuration_error()
    {
        var method = typeof(BindNeverNestedTypeModelService)
            .GetMethod(nameof(BindNeverNestedTypeModelService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverNestedTypeModelService), method));

        Assert.Contains("Nested", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_record_constructor_parameter_throws_configuration_error()
    {
        var method = typeof(BindNeverRecordService)
            .GetMethod(nameof(BindNeverRecordService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverRecordService), method));

        Assert.Contains("constructor parameter", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_polymorphic_derived_property_throws_configuration_error()
    {
        var method = typeof(BindNeverPolymorphicService)
            .GetMethod(nameof(BindNeverPolymorphicService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverPolymorphicService), method));

        Assert.Contains("BindNever", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_attribute_on_record_constructor_parameter_throws_configuration_error()
    {
        var method = typeof(ConstructorValidationService)
            .GetMethod(nameof(ConstructorValidationService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(ConstructorValidationService), method));

        Assert.Contains("constructor parameter", exception.Message, StringComparison.Ordinal);
        Assert.Contains("[property:", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_attribute_on_record_property_is_accepted()
    {
        var method = typeof(PropertyValidationService)
            .GetMethod(nameof(PropertyValidationService.Post))!;

        ParameterDefinition parameter = Assert.Single(
            DynamicHttpDiscovery.BuildParameters(typeof(PropertyValidationService), method));

        Assert.True(parameter.RequiresObjectValidation);
    }

    [Fact]
    public void Validation_attribute_on_constructor_parameter_matches_property_case_insensitively()
    {
        // C# convention: camelCase constructor parameter, PascalCase property. The property
        // carries the same attribute, so this is supported and must not be rejected.
        var method = typeof(ConstructorCaseService)
            .GetMethod(nameof(ConstructorCaseService.Post))!;

        ParameterDefinition parameter = Assert.Single(
            DynamicHttpDiscovery.BuildParameters(typeof(ConstructorCaseService), method));

        Assert.True(parameter.RequiresObjectValidation);
    }

    [Fact]
    public void Antiforgery_attribute_on_interface_method_is_honored()
    {
        var endpoints = DynamicHttpDiscovery.Build([typeof(DiscoveryTests).Assembly]);
        var endpoint = Assert.Single(endpoints, x => x.ServiceType == typeof(InterfaceAntiforgeryService));

        Assert.True(endpoint.RequireAntiforgery);
    }

    [Theory]
    [InlineData(nameof(WhitespaceAuthorizationService.WhitespacePolicy))]
    [InlineData(nameof(WhitespaceAuthorizationService.WhitespaceRoles))]
    [InlineData(nameof(WhitespaceAuthorizationService.WhitespaceSchemes))]
    [InlineData(nameof(WhitespaceAuthorizationService.WhitespaceFrameworkPolicy))]
    public void Whitespace_authorization_values_throw_configuration_error(string methodName)
    {
        var method = typeof(WhitespaceAuthorizationService).GetMethod(methodName)!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.GetAuthorization(typeof(WhitespaceAuthorizationService), method));

        Assert.Contains("whitespace-only", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Unspecified_authorization_values_remain_null()
    {
        var method = typeof(WhitespaceAuthorizationService)
            .GetMethod(nameof(WhitespaceAuthorizationService.Plain))!;

        var authorization = Assert.Single(
            DynamicHttpDiscovery.GetAuthorization(typeof(WhitespaceAuthorizationService), method));

        Assert.Null(authorization.Policy);
        Assert.Null(authorization.Roles);
        Assert.Null(authorization.AuthenticationSchemes);
    }

    [Fact]
    public void Service_without_public_constructor_throws_configuration_error()
    {
        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateServiceType(typeof(UnconstructibleService)));

        Assert.Contains("constructor", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ref_return_endpoint_method_throws_configuration_error()
    {
        var method = typeof(RefReturnEndpoint).GetMethod(nameof(RefReturnEndpoint.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateEndpointMethod(typeof(RefReturnEndpoint), method));

        Assert.Contains("by reference", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ref_struct_return_endpoint_method_throws_configuration_error()
    {
        var method = typeof(SpanReturnEndpoint).GetMethod(nameof(SpanReturnEndpoint.Get))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateEndpointMethod(typeof(SpanReturnEndpoint), method));

        Assert.Contains("ref struct", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ref_struct_parameter_throws_configuration_error()
    {
        var method = typeof(SpanParameterEndpoint).GetMethod(nameof(SpanParameterEndpoint.Get))!;
        var parameters = DynamicHttpDiscovery.BuildParameters(typeof(SpanParameterEndpoint), method);

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateParameters(
                "/api/span", parameters, typeof(SpanParameterEndpoint), method));

        Assert.Contains("ref struct", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Multi_dimensional_array_query_parameter_throws_configuration_error()
    {
        var method = typeof(MultiDimensionalArrayQuery)
            .GetMethod(nameof(MultiDimensionalArrayQuery.Get))!;
        var parameters = DynamicHttpDiscovery.BuildParameters(
            typeof(MultiDimensionalArrayQuery), method);

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateParameters(
                "/api/md", parameters, typeof(MultiDimensionalArrayQuery), method));

        Assert.Contains("single-dimensional arrays", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(typeof(RouteArrayEndpoint))]
    [InlineData(typeof(RouteListEndpoint))]
    public void Collection_route_parameter_throws_configuration_error(Type endpointType)
    {
        var method = endpointType.GetMethod(nameof(RouteArrayEndpoint.Get))!;
        var parameters = DynamicHttpDiscovery.BuildParameters(endpointType, method);

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateParameters(
                "/api/route-collection/{ids}", parameters, endpointType, method));

        Assert.Contains("route parameters are single-valued", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindNever_on_nested_collection_element_throws_configuration_error()
    {
        var method = typeof(BindNeverNestedCollectionService)
            .GetMethod(nameof(BindNeverNestedCollectionService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(BindNeverNestedCollectionService), method));

        Assert.Contains("BindNever", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_attribute_on_nested_collection_constructor_parameter_throws_configuration_error()
    {
        var method = typeof(NestedConstructorValidationService)
            .GetMethod(nameof(NestedConstructorValidationService.Post))!;

        var exception = Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.BuildParameters(typeof(NestedConstructorValidationService), method));

        Assert.Contains("constructor parameter", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/api/{id:int}", "/api/{id:datetime}")]
    [InlineData("/api/{id:alpha}", "/api/{id:datetime}")]
    [InlineData("/api/{id:bool}", "/api/{id:alpha}")]
    [InlineData("/api/{id:int}", "/api/{id:guid}")]
    [InlineData("/api/{id:long}", "/api/{id:guid}")]
    [InlineData("/api/{id:min(1)}", "/api/{id:guid}")]
    [InlineData("/api/{id:double}", "/api/{id:guid}")]
    [InlineData("/api/{id:float}", "/api/{id:guid}")]
    [InlineData("/api/{id:decimal}", "/api/{id:guid}")]
    [InlineData("/api/{id:alpha}", "/api/{id:guid}")]
    public void Overlapping_constraints_conflict(string left, string right)
    {
        EndpointDefinition[] endpoints =
        [
            CreateEndpoint(left),
            CreateEndpoint(right)
        ];

        Assert.Throws<DynamicHttpConfigurationException>(() =>
            DynamicHttpDiscovery.ValidateConflicts(endpoints));
    }

    [Fact]
    public void Disjoint_constraint_families_do_not_conflict()
    {
        EndpointDefinition[] endpoints =
        [
            CreateEndpoint("/api/{id:bool}"),
            CreateEndpoint("/api/{id:int}")
        ];

        DynamicHttpDiscovery.ValidateConflicts(endpoints);
    }

    private const string TestScheme = "Test";

    private static EndpointDefinition CreateEndpoint(string route) => new(
        typeof(DiscoveryTests),
        typeof(object).GetMethod(nameof(ToString))!,
        route,
        "GET",
        [],
        static (_, _) => null,
        false,
        [],
        [],
        [],
        null);


    [HttpService("/api/test")]
    public sealed class TestService
    {
        [HttpGet("/{id}")]
        public string Get([FromRoute] int id) => id.ToString();
    }

    [DynamicAllowAnonymous]
    private sealed class AnonymousClassAuthorizeMethod
    {
        [DynamicAuthorize(Policy = "p")]
        public string Get() => "x";
    }

    private sealed class AuthorizeAndAnonymousMethod
    {
        [DynamicAuthorize(Policy = "p")]
        [DynamicAllowAnonymous]
        public string Get() => "x";
    }

    [DynamicAuthorize(Policy = "p")]
    [DynamicAllowAnonymous]
    private sealed class AuthorizedAndAnonymousClass
    {
        public string Get() => "x";
    }

    [DynamicAuthorize(Policy = "p")]
    private sealed class AuthorizedClassAnonymousMethod
    {
        [DynamicAllowAnonymous]
        public string Get() => "x";
    }

    [DynamicAuthorize(Policy = "p")]
    private sealed class AuthorizedClass
    {
        public string Get() => "x";
    }

    [HttpService("/api/catch")]
    private sealed class CatchAllService
    {
        [HttpGet("/{*path}")]
        public string Get([FromRoute] string path) => path;
    }

    [HttpService("/api/templates")]
    private sealed class RouteTemplateService
    {
        [HttpGet("/optional/{id?}")]
        public string Optional([FromRoute] int? id) => id?.ToString() ?? "none";

        [HttpGet("/constrained/{id:int}")]
        public string Constrained([FromRoute] int id) => id.ToString();
    }

    private sealed class MultipleHttpMethods
    {
        [HttpGet]
        [HttpPost]
        public string Get() => "x";
    }

    private sealed class StaticEndpoint
    {
        [HttpGet]
        public static string Get() => "x";
    }

    private sealed class GenericEndpoint
    {
        [HttpGet]
        public T Get<T>() => default!;
    }

    private sealed class MultipleBindingAttributes
    {
        public string Get([FromQuery][FromBody] string value) => value;
    }

    private sealed class BadRouteParameter
    {
        public string Get([FromRoute] int id) => id.ToString();
    }

    private sealed class MultipleBodies
    {
        public string Get(BodyOne first, BodyTwo second) => $"{first.GetHashCode()}{second.GetHashCode()}";
    }

    private sealed class MultiDimensionalArrayQuery
    {
        public string Get([FromQuery] int[,] ids) => ids.Length.ToString();
    }

    private sealed class RouteArrayEndpoint
    {
        public string Get([FromRoute] int[] ids) => string.Join(",", ids);
    }

    private sealed class RouteListEndpoint
    {
        public string Get([FromRoute] List<int> ids) => string.Join(",", ids);
    }

    private sealed class BodyOne { }

    private sealed class BodyTwo { }

    private sealed class GenericService<T>
    {
        public T Value { get; } = default!;
    }

    // The route prefix differs from the public FrameworkAuthorizationService used by the
    // integration tests: both types live in the same test assembly, so sharing a prefix would
    // be reported as a conflicting-endpoint configuration error by every whole-assembly scan.
    [HttpService("/api/discovery-framework-auth")]
    [Authorize(Policy = "read", AuthenticationSchemes = TestScheme)]
    private sealed class FrameworkAuthorizedService
    {
        [HttpGet("/protected")]
        public string Protected() => "protected";

        [HttpGet("/public")]
        [AllowAnonymous]
        public string Public() => "public";
    }

    private sealed class FrameworkAuthorizeAndAnonymous
    {
        [Authorize]
        [AllowAnonymous]
        public string Get() => "x";
    }

    private sealed class MvcBindingService
    {
        public string Get([Microsoft.AspNetCore.Mvc.FromQuery] string value) => value;
    }

    private sealed class BindNeverBodyService
    {
        public string Post([FromBody] BindNeverBody body) => body.Secret;
    }

    private sealed class BindNeverBody
    {
        [BindNever]
        public string Secret { get; set; } = string.Empty;
    }

    private sealed class BindNeverCollectionService
    {
        public string Post([FromBody] BindNeverCollectionBody body) => body.Items.Count.ToString();
    }

    private sealed class BindNeverCollectionBody
    {
        public List<BindNeverItem> Items { get; set; } = [];
    }

    private sealed class BindNeverNestedCollectionService
    {
        public string Post([FromBody] BindNeverNestedCollectionBody body) =>
            body.Items.Count.ToString();
    }

    private sealed class BindNeverNestedCollectionBody
    {
        public List<List<BindNeverItem>> Items { get; set; } = [];
    }

    private sealed class NestedConstructorValidationService
    {
        public string Post([FromBody] NestedConstructorValidationBody body) =>
            body.Items.Count.ToString();
    }

    private sealed class NestedConstructorValidationBody
    {
        public List<List<ConstructorValidatedRecord>> Items { get; set; } = [];
    }

    private sealed class BindNeverItem
    {
        [BindNever]
        public string Secret { get; set; } = string.Empty;
    }

    private sealed class BindNeverParameterService
    {
        public string Get([BindNever] string value) => value;
    }

    [HttpService("/api/antiforgery")]
    private sealed class AntiforgeryService
    {
        [HttpPost]
        [DynamicAntiforgery]
        public string Create() => "created";
    }

    private sealed class ValidatedParameterService
    {
        public string Get([FromQuery, Range(1, 10)] int page) => page.ToString();
    }

    private sealed class AsyncVoidEndpoint
    {
        [HttpGet]
        public async void Get() => await Task.Yield();
    }

    private sealed class AsParametersBindingService
    {
        public string Get([Microsoft.AspNetCore.Http.AsParameters] int value) => value.ToString();
    }

    private sealed class KeyedServicesBindingService
    {
        public string Get(
            [Microsoft.Extensions.DependencyInjection.FromKeyedServices("key")] int value) =>
            value.ToString();
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class HttpPropFindAttribute(string template = "") : HttpMethodAttribute(template)
    {
        public override string Method => "PROPFIND";
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class HttpEmptyMethodAttribute : HttpMethodAttribute
    {
        public override string Method => string.Empty;
    }

    [HttpService("/api/custom-verb")]
    private sealed class CustomVerbService
    {
        [HttpPropFind]
        public string Get() => "custom";
    }

    [HttpService("/api/produces")]
    [ProducesResponseType(200)]
    private sealed class DuplicateProducesService
    {
        [HttpGet]
        [ProducesResponseType(200)]
        public string Get() => "x";
    }

    private sealed class BindNeverRootCollectionService
    {
        public string Post([FromBody] List<BindNeverItem> items) => items.Count.ToString();
    }

    private sealed class BindNeverRootArrayService
    {
        public string Post([FromBody] BindNeverItem[] items) => items.Length.ToString();
    }

    private interface IInterfaceAntiforgery
    {
        [DynamicAntiforgery]
        string Create();
    }

    [HttpService("/api/antiforgery-interface")]
    private sealed class InterfaceAntiforgeryService : IInterfaceAntiforgery
    {
        [HttpPost("/create")]
        public string Create() => "created";
    }

    private sealed class WhitespaceAuthorizationService
    {
        [DynamicAuthorize(Policy = " ")]
        public string WhitespacePolicy() => "x";

        [DynamicAuthorize(Roles = " ")]
        public string WhitespaceRoles() => "x";

        [DynamicAuthorize(AuthenticationSchemes = " ")]
        public string WhitespaceSchemes() => "x";

        [Authorize(Policy = " ")]
        public string WhitespaceFrameworkPolicy() => "x";

        [Authorize]
        public string Plain() => "x";
    }

    private sealed class UnconstructibleService
    {
        private UnconstructibleService() { }
    }

    private sealed class RefReturnEndpoint
    {
        private int _value;

        public ref int Get() => ref _value;
    }

    private sealed class SpanReturnEndpoint
    {
        public Span<int> Get() => new int[1];
    }

    private sealed class SpanParameterEndpoint
    {
        public string Get(Span<int> values) => values.Length.ToString();
    }

    private sealed class BindNeverTypeModelService
    {
        public string Post([FromBody] BindNeverTypeModel body) => body.Name;
    }

    [BindNever]
    private sealed class BindNeverTypeModel
    {
        public string Name { get; set; } = string.Empty;
    }

    private sealed class BindNeverNestedTypeModelService
    {
        public string Post([FromBody] BindNeverNestedTypeModel body) => body.Nested.Name;
    }

    private sealed class BindNeverNestedTypeModel
    {
        public BindNeverNestedTypeChild Nested { get; set; } = new();
    }

    [BindNever]
    private sealed class BindNeverNestedTypeChild
    {
        public string Name { get; set; } = string.Empty;
    }

    private sealed class BindNeverRecordService
    {
        public string Post([FromBody] BindNeverRecord body) => body.Secret;
    }

    private sealed record BindNeverRecord([BindNever] string Secret);

    private sealed class BindNeverPolymorphicService
    {
        public string Post([FromBody] BindNeverPolymorphicBase body) => body.GetType().Name;
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(BindNeverPolymorphicDerived), "derived")]
    private abstract class BindNeverPolymorphicBase
    {
    }

    private sealed class BindNeverPolymorphicDerived : BindNeverPolymorphicBase
    {
        [BindNever]
        public string Secret { get; set; } = string.Empty;
    }

    private sealed class ConstructorValidationService
    {
        public string Post([FromBody] ConstructorValidatedRecord body) =>
            body.Quantity.ToString();
    }

    private sealed record ConstructorValidatedRecord([Range(1, 10)] int Quantity);

    private sealed class PropertyValidationService
    {
        public string Post([FromBody] PropertyValidatedRecord body) =>
            body.Quantity.ToString();
    }

    private sealed record PropertyValidatedRecord([property: Range(1, 10)] int Quantity);

    private sealed class ConstructorCaseService
    {
        public string Post([FromBody] ConstructorCaseModel body) => body.Name;
    }

    private sealed class ConstructorCaseModel
    {
        public ConstructorCaseModel([Required] string name) => Name = name;

        [Required]
        public string Name { get; }
    }
}
