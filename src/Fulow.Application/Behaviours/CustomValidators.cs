using FluentValidation;
using Fulow.Application.Dtos.TranslationDtos;
using Milvasoft.Core.Abstractions.Localization;
using Milvasoft.Types.Structs;

namespace Fulow.Application.Behaviours;

/// <summary>
/// Feature query validations.
/// </summary>
public sealed class NameDescriptionTranslationDtoValidator : AbstractValidator<NameDescriptionTranslationDto>
{
    ///<inheritdoc cref="NameDescriptionTranslationDtoValidator"/>
    public NameDescriptionTranslationDtoValidator(IMilvaLocalizer localizer)
    {
        RuleFor(query => query.Name)
            .NotNullOrEmpty(localizer, MessageKey.GlobalName)
            .MaximumLength(100)
            .WithMessage(localizer[MessageKey.MaxLengthReached, localizer[MessageKey.GlobalName], 100]);

        RuleFor(query => query.Description)
            .MaximumLength(5000)
            .WithMessage(localizer[MessageKey.MaxLengthReached, localizer[MessageKey.GlobalDescription], 5000]);

        RuleFor(query => query.LanguageId)
            .NotBeDefaultData()
            .WithMessage(localizer[MessageKey.DefaultValueCannotModify])
            .GreaterThan(0)
            .WithMessage(localizer[MessageKey.PleaseSendCorrect, localizer[MessageKey.Language]]);
    }
}

/// <summary>
/// Feature query validations.
/// </summary>
public sealed class UpdateNameDescriptionTranslationDtoValidator : AbstractValidator<UpdateProperty<List<NameDescriptionTranslationDto>>>
{
    ///<inheritdoc cref="UpdateNameDescriptionTranslationDtoValidator"/>
    public UpdateNameDescriptionTranslationDtoValidator(IMilvaLocalizer localizer)
    {
        RuleFor(query => query)
            .NotNullOrEmpty(localizer, MessageKey.GlobalName)
            .When(q => q.IsUpdated);

        RuleForEach(query => query.Value)
            .SetValidator(new NameDescriptionTranslationDtoValidator(localizer))
            .When(query => query.IsUpdated);
    }
}