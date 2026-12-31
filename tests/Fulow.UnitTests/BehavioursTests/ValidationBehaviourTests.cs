using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Fulow.Application;
using Fulow.Application.Dtos.RoleDtos;
using Fulow.Application.Features.Account.Logout;
using Fulow.Application.Features.Roles.CreateRole;
using Fulow.Application.Features.Roles.GetRoleList;
using Fulow.Application.Utils.Constants;
using Fulow.Application.Utils.Extensions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Milvasoft.Components.CQRS.Validation;
using Milvasoft.Components.Rest.Enums;
using Milvasoft.Components.Rest.MilvaResponse;
using Milvasoft.Core.Abstractions.Localization;
using Milvasoft.Interception.Interceptors.Response;
using Milvasoft.Types.Classes;
using Moq;
using System.Net;

namespace Fulow.UnitTests.BehavioursTests;

[Trait("Behaviours Unit Tests", "ValidationBehaviour unit tests.")]
public class ValidationBehaviourTests
{
    #region Test Types

    public record TestRequest : IRequest<Response>
    {
        public string Name { get; init; }
    }

    public record TestGenericRequest : IRequest<Response<string>>
    {
        public string Name { get; init; }
    }

    public record TestListRequest : IRequest<ListResponse<string>>
    {
        public string Name { get; init; }
    }

    #endregion

    #region ValidationBehaviorForResponse - No Validators

    [Fact]
    public async Task Handle_NoValidators_ShouldCallNextDelegate()
    {
        // Arrange
        var validators = Enumerable.Empty<IValidator<TestRequest>>();
        var serviceProvider = new Mock<IServiceProvider>();
        var behavior = new ValidationBehaviorForResponse<TestRequest, Response>(validators, serviceProvider.Object);
        var request = new TestRequest { Name = "Test" };
        var expectedResponse = new Response { IsSuccess = true };
        var next = new RequestHandlerDelegate<Response>((ct) => Task.FromResult(expectedResponse));

        // Act
        var result = await behavior.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().BeSameAs(expectedResponse);
    }

    #endregion

    #region ValidationBehaviorForResponse - Validation Passes

    [Fact]
    public async Task Handle_ValidationPasses_ShouldCallNextDelegate()
    {
        // Arrange
        var mockValidator = new Mock<IValidator<TestRequest>>();
        mockValidator.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestRequest>>(), default))
                     .ReturnsAsync(new ValidationResult());
        var validators = new[] { mockValidator.Object };
        var serviceProvider = new Mock<IServiceProvider>();
        var behavior = new ValidationBehaviorForResponse<TestRequest, Response>(validators, serviceProvider.Object);
        var request = new TestRequest { Name = "Test" };
        var expectedResponse = new Response { IsSuccess = true };
        var next = new RequestHandlerDelegate<Response>((ct) => Task.FromResult(expectedResponse));

        // Act
        var result = await behavior.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().BeSameAs(expectedResponse);
    }

    #endregion

    #region ValidationBehaviorForResponse - Validation Fails (Response)

    [Fact]
    public async Task Handle_ValidationFails_ForResponse_ShouldReturnFailureResponse()
    {
        // Arrange
        var validationFailures = new List<ValidationFailure>
        {
            new("Name", "Name is required.")
        };
        var mockValidator = new Mock<IValidator<TestRequest>>();
        mockValidator.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestRequest>>(), default))
                     .ReturnsAsync(new ValidationResult(validationFailures));
        var validators = new[] { mockValidator.Object };
        var serviceProvider = new Mock<IServiceProvider>();
        var behavior = new ValidationBehaviorForResponse<TestRequest, Response>(validators, serviceProvider.Object);
        var request = new TestRequest { Name = "" };
        var next = new RequestHandlerDelegate<Response>((ct) => Task.FromResult(new Response()));

        // Act
        var result = await behavior.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be((int)HttpStatusCode.BadRequest);
    }

    #endregion

    #region ValidationBehaviorForResponse - Validation Fails (Response<T>)

    [Fact]
    public async Task Handle_ValidationFails_ForGenericResponse_ShouldReturnFailureResponse()
    {
        // Arrange
        var validationFailures = new List<ValidationFailure>
        {
            new("Name", "Name is required.")
        };
        var mockValidator = new Mock<IValidator<TestGenericRequest>>();
        mockValidator.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestGenericRequest>>(), default))
                     .ReturnsAsync(new ValidationResult(validationFailures));
        var validators = new[] { mockValidator.Object };
        var mockResponseInterceptionOptions = new Mock<IResponseInterceptionOptions>();
        mockResponseInterceptionOptions.Setup(o => o.TranslateResultMessages).Returns(false);
        var serviceProvider = new Mock<IServiceProvider>();
        serviceProvider.Setup(s => s.GetService(typeof(IResponseInterceptionOptions)))
                       .Returns(mockResponseInterceptionOptions.Object);
        var behavior = new ValidationBehaviorForResponse<TestGenericRequest, Response<string>>(validators, serviceProvider.Object);
        var request = new TestGenericRequest { Name = "" };
        var next = new RequestHandlerDelegate<Response<string>>((ct) => Task.FromResult(new Response<string>()));

        // Act
        var result = await behavior.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be((int)HttpStatusCode.BadRequest);
    }

    #endregion

    #region ValidationBehaviorForResponse - Validation Fails (ListResponse<T>)

    [Fact]
    public async Task Handle_ValidationFails_ForListResponse_ShouldReturnFailureResponse()
    {
        // Arrange
        var validationFailures = new List<ValidationFailure>
        {
            new("Name", "Name is required.")
        };
        var mockValidator = new Mock<IValidator<TestListRequest>>();
        mockValidator.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestListRequest>>(), default))
                     .ReturnsAsync(new ValidationResult(validationFailures));
        var validators = new[] { mockValidator.Object };
        var mockResponseInterceptionOptions = new Mock<IResponseInterceptionOptions>();
        mockResponseInterceptionOptions.Setup(o => o.TranslateResultMessages).Returns(false);
        var serviceProvider = new Mock<IServiceProvider>();
        serviceProvider.Setup(s => s.GetService(typeof(IResponseInterceptionOptions)))
                       .Returns(mockResponseInterceptionOptions.Object);
        var behavior = new ValidationBehaviorForResponse<TestListRequest, ListResponse<string>>(validators, serviceProvider.Object);
        var request = new TestListRequest { Name = "" };
        var next = new RequestHandlerDelegate<ListResponse<string>>((ct) => Task.FromResult(new ListResponse<string>()));

        // Act
        var result = await behavior.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be((int)HttpStatusCode.BadRequest);
    }

    #endregion

    #region ValidationBehaviorForResponse - Multiple Validators

    [Fact]
    public async Task Handle_MultipleValidatorsAllPass_ShouldCallNextDelegate()
    {
        // Arrange
        var mockValidator1 = new Mock<IValidator<TestRequest>>();
        mockValidator1.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestRequest>>(), default))
                      .ReturnsAsync(new ValidationResult());
        var mockValidator2 = new Mock<IValidator<TestRequest>>();
        mockValidator2.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestRequest>>(), default))
                      .ReturnsAsync(new ValidationResult());
        var validators = new[] { mockValidator1.Object, mockValidator2.Object };
        var serviceProvider = new Mock<IServiceProvider>();
        var behavior = new ValidationBehaviorForResponse<TestRequest, Response>(validators, serviceProvider.Object);
        var request = new TestRequest { Name = "Test" };
        var expectedResponse = new Response { IsSuccess = true };
        var next = new RequestHandlerDelegate<Response>((ct) => Task.FromResult(expectedResponse));

        // Act
        var result = await behavior.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().BeSameAs(expectedResponse);
    }

    [Fact]
    public async Task Handle_MultipleValidatorsOneFails_ShouldReturnFailureResponse()
    {
        // Arrange
        var mockValidator1 = new Mock<IValidator<TestRequest>>();
        mockValidator1.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestRequest>>(), default))
                      .ReturnsAsync(new ValidationResult());
        var mockValidator2 = new Mock<IValidator<TestRequest>>();
        mockValidator2.Setup(v => v.ValidateAsync(It.IsAny<ValidationContext<TestRequest>>(), default))
                      .ReturnsAsync(new ValidationResult(new List<ValidationFailure>
                      {
                          new("Name", "Name is required.")
                      }));
        var validators = new[] { mockValidator1.Object, mockValidator2.Object };
        var serviceProvider = new Mock<IServiceProvider>();
        var behavior = new ValidationBehaviorForResponse<TestRequest, Response>(validators, serviceProvider.Object);
        var request = new TestRequest { Name = "" };
        var next = new RequestHandlerDelegate<Response>((ct) => Task.FromResult(new Response()));

        // Act
        var result = await behavior.Handle(request, next, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be((int)HttpStatusCode.BadRequest);
    }

    #endregion

    #region With the registrations of the application

    [Fact]
    public async Task InvalidRequest_ShouldBeAnsweredWithTheValidationMessages()
    {
        var (response, handled) = await SendAsync<CreateRoleCommand, Response<int>>(new CreateRoleCommand());

        handled.Should().BeFalse();
        AssertValidationFailure(response, $"{MessageKey.CannotBeEmpty}|{MessageKey.GlobalName}");
        response.Metadatas.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task InvalidRequest_ShouldBeAnsweredWithEveryMessageOnce_WhenTheResponseHasNoData()
    {
        var (response, handled) = await SendAsync<LogoutCommand, Response>(new LogoutCommand { UserName = "test-user" });

        handled.Should().BeFalse();
        response.Messages.Should().Contain(m => m.Message == MessageKey.PossibleUIError);
        AssertValidationFailure(response, [.. response.Messages.Select(m => m.Message).Distinct()]);
    }

    [Fact]
    public async Task InvalidRequest_ShouldBeAnsweredWithTheMetadataOfTheData_WhenTheClientAsksForIt()
    {
        var validator = new InlineValidator<GetRoleListQuery>();
        validator.RuleFor(q => q.PageNumber).NotNull().WithMessage(MessageKey.InvalidParameterException);

        var (response, handled) = await SendAsync<GetRoleListQuery, ListResponse<RoleListDto>>(new GetRoleListQuery(), validator, generateMetadata: true);

        handled.Should().BeFalse();
        AssertValidationFailure(response, MessageKey.InvalidParameterException);
        response.Metadatas.Should().Contain(m => m.Name.Equals(nameof(RoleListDto.Name), StringComparison.OrdinalIgnoreCase), "the metadata describes the data also when there is none");
    }

    [Fact]
    public async Task ValidRequest_ShouldReachTheHandler()
    {
        var (response, handled) = await SendAsync<CreateRoleCommand, Response<int>>(new CreateRoleCommand { Name = "Viewer" });

        handled.Should().BeTrue();
        response.IsSuccess.Should().BeTrue();
    }

    private static void AssertValidationFailure(Response response, params string[] messages)
    {
        response.IsSuccess.Should().BeFalse();
        response.StatusCode.Should().Be((int)HttpStatusCode.BadRequest);
        response.Messages.Select(m => m.Message).Should().Equal(messages);
        response.Messages.Should().OnlyContain(m => m.Key == string.Empty && m.Type == MessageType.Validation);
    }

    private static async Task<(TResponse Response, bool Handled)> SendAsync<TRequest, TResponse>(TRequest request,
                                                                                                IValidator<TRequest> additionalValidator = null,
                                                                                                bool generateMetadata = false)
        where TRequest : IRequest<TResponse>
        where TResponse : Response, new()
    {
        var localizer = new Mock<IMilvaLocalizer>();
        localizer.Setup(l => l[It.IsAny<string>()]).Returns((string key) => new LocalizedValue(key, key));
        localizer.Setup(l => l[It.IsAny<string>(), It.IsAny<object[]>()]).Returns((string key, object[] args) => new LocalizedValue(key, string.Join('|', [key, .. args])));

        var httpContext = new DefaultHttpContext();

        if (generateMetadata)
            httpContext.Request.Headers[GlobalConstant.GenerateMetadataHeaderKey] = "true";

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton(localizer.Object);
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = httpContext });
        services.AddSingleton<IResponseInterceptionOptions>(new ResponseInterceptionOptions { TranslateResultMessages = true, GenerateMetadataFunc = FulowExtensions.GenerateMetadata });
        services.AddApplicationServices([ApplicationAssembly.Assembly]);

        if (additionalValidator != null)
            services.AddSingleton(additionalValidator);

        await using var serviceProvider = services.BuildServiceProvider();
        await using var scope = serviceProvider.CreateAsyncScope();

        var behavior = scope.ServiceProvider.GetServices<IPipelineBehavior<TRequest, TResponse>>().Should().ContainSingle().Subject;
        var handled = false;

        var response = await behavior.Handle(request, _ =>
        {
            handled = true;

            return Task.FromResult(new TResponse { IsSuccess = true });
        }, CancellationToken.None);

        return (response, handled);
    }

    #endregion
}
