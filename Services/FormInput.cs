using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;

namespace SafeLearnKids.Web.Services;

/// <summary>
/// Form text is trimmed before validation, so " a " cannot pass a minimum length and then be saved as "a" (BUG-057).
/// Secrets (passwords, PINs, tokens, keys) are bound exactly as typed.
/// </summary>
public sealed class TrimmedStringBinderProvider : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context)
    {
        if (context.Metadata.ModelType != typeof(string) || context.BindingInfo.BindingSource is { } source && source != BindingSource.Form && source != BindingSource.Query && source != BindingSource.ModelBinding)
            return null;
        var name = context.Metadata.PropertyName ?? context.Metadata.ParameterName ?? "";
        if (context.Metadata.DataTypeName == nameof(DataType.Password) || IsSecret(name)) return null;
        return new TrimmedStringBinder();
    }

    private static bool IsSecret(string name) =>
        new[] { "Password", "Pin", "Token", "Key", "Code", "Secret" }.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));

    private sealed class TrimmedStringBinder : IModelBinder
    {
        public Task BindModelAsync(ModelBindingContext context)
        {
            var result = context.ValueProvider.GetValue(context.ModelName);
            if (result == ValueProviderResult.None) return Task.CompletedTask;
            context.ModelState.SetModelValue(context.ModelName, result);
            var value = result.FirstValue?.Trim();
            if (string.IsNullOrEmpty(value) && context.ModelMetadata.ConvertEmptyStringToNull) value = null;
            context.Result = ModelBindingResult.Success(value);
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// A form MVC cannot read (too large, too many fields) leaves the action's model null. Answer 400 before the action runs,
/// for every controller, instead of each action failing on a null model (FIX-06). Parameters declared nullable are the
/// action's own business, and JSON bodies are answered by their controllers.
/// </summary>
public sealed class UnreadableFormFilter : IActionFilter
{
    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.ModelState.IsValid) return;
        foreach (var parameter in context.ActionDescriptor.Parameters.OfType<ControllerParameterDescriptor>())
        {
            var type = parameter.ParameterType;
            if (type.IsValueType || type == typeof(string) || parameter.BindingInfo?.BindingSource == BindingSource.Body) continue;
            if (context.ActionArguments.TryGetValue(parameter.Name, out var value) && value is not null) continue;
            if (new NullabilityInfoContext().Create(parameter.ParameterInfo).WriteState == NullabilityState.Nullable) continue;
            context.Result = new StatusCodeResult(StatusCodes.Status400BadRequest);
            return;
        }
    }

    public void OnActionExecuted(ActionExecutedContext context) { }
}

/// <summary>
/// Validation and model-binding messages in Vietnamese for every form, also where an attribute names no message (BUG-059).
/// </summary>
public sealed class VietnameseValidationMetadata : IValidationMetadataProvider
{
    public void CreateValidationMetadata(ValidationMetadataProviderContext context)
    {
        // A bool or number property is required by nature; MVC then adds its own English "field is required" to the page.
        // An explicit Vietnamese Required takes its place (it always passes on the server, the value is never null).
        var type = context.Key.ModelType;
        if (context.Key.MetadataKind == ModelMetadataKind.Property && type.IsValueType && Nullable.GetUnderlyingType(type) is null
            && !context.ValidationMetadata.ValidatorMetadata.OfType<RequiredAttribute>().Any())
            context.ValidationMetadata.ValidatorMetadata.Add(new RequiredAttribute { ErrorMessage = "Vui lòng nhập thông tin này." });
        foreach (var attribute in context.ValidationMetadata.ValidatorMetadata.OfType<ValidationAttribute>())
        {
            if (attribute.ErrorMessage is not null || attribute.ErrorMessageResourceName is not null) continue;
            attribute.ErrorMessage = attribute switch
            {
                RequiredAttribute => "Vui lòng nhập thông tin này.",
                StringLengthAttribute { MinimumLength: > 0 } => "Cần từ {2} đến {1} ký tự.",
                StringLengthAttribute => "Tối đa {1} ký tự.",
                MaxLengthAttribute => "Tối đa {1} ký tự.",
                MinLengthAttribute => "Cần ít nhất {1} ký tự.",
                RangeAttribute => "Giá trị phải trong khoảng {1} đến {2}.",
                EmailAddressAttribute => "Email không hợp lệ.",
                CompareAttribute => "Hai giá trị không khớp.",
                UrlAttribute => "Đường dẫn không hợp lệ.",
                PhoneAttribute => "Số điện thoại không hợp lệ.",
                RegularExpressionAttribute => "Không đúng định dạng.",
                _ => null
            };
        }
    }

    public static void Use(MvcOptions options)
    {
        options.ModelMetadataDetailsProviders.Add(new VietnameseValidationMetadata());
        var messages = options.ModelBindingMessageProvider;
        messages.SetValueMustNotBeNullAccessor(_ => "Vui lòng nhập giá trị này.");
        messages.SetMissingBindRequiredValueAccessor(name => $"Thiếu giá trị cho {name}.");
        messages.SetMissingKeyOrValueAccessor(() => "Thiếu giá trị.");
        messages.SetMissingRequestBodyRequiredValueAccessor(() => "Thiếu dữ liệu gửi lên.");
        messages.SetAttemptedValueIsInvalidAccessor((value, name) => $"Giá trị '{value}' không hợp lệ.");
        messages.SetNonPropertyAttemptedValueIsInvalidAccessor(value => $"Giá trị '{value}' không hợp lệ.");
        messages.SetUnknownValueIsInvalidAccessor(name => "Giá trị không hợp lệ.");
        messages.SetNonPropertyUnknownValueIsInvalidAccessor(() => "Giá trị không hợp lệ.");
        messages.SetValueIsInvalidAccessor(value => $"Giá trị '{value}' không hợp lệ.");
        messages.SetValueMustBeANumberAccessor(name => "Vui lòng nhập một số.");
        messages.SetNonPropertyValueMustBeANumberAccessor(() => "Vui lòng nhập một số.");
    }
}
