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
            var value = VisibleText.Clean(result.FirstValue);
            if (string.IsNullOrEmpty(value) && context.ModelMetadata.ConvertEmptyStringToNull) value = null;
            context.Result = ModelBindingResult.Success(value);
            return Task.CompletedTask;
        }
    }
}

/// <summary>
/// What a person can see of a typed text: trimmed, composed (NFC, so "a" + accent finds "á"), and without control and
/// direction characters. Text with nothing visible in it is empty, so a name cannot be invisible (QA-21). Joiners stay:
/// emoji such as a family are several signs held together by them.
/// </summary>
public static class VisibleText
{
    public static string? Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var kept = new System.Text.StringBuilder(text.Length);
        foreach (var sign in text)
            if (!(char.IsControl(sign) && sign is not ('\n' or '\r' or '\t')) && sign is not ('\u200B' or '\uFEFF' or '\u2060' or '\u200E' or '\u200F' or >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
                kept.Append(sign);
        var clean = kept.ToString().Trim();
        try
        {
            clean = clean.Normalize(System.Text.NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Broken surrogate pairs cannot be composed; the text stays as typed.
        }
        return clean.EnumerateRunes().Any(Visible) ? clean : string.Empty;
    }

    private static bool Visible(System.Text.Rune sign) => System.Text.Rune.GetUnicodeCategory(sign) is not (
            System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.NonSpacingMark
            or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.SpaceSeparator
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
        // Letters by category that are drawn as nothing: Hangul fillers and the blank Braille pattern.
        && sign.Value is not (0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800);
}

/// <summary>
/// true/false from a form. Any other value is a validation error and is put back as "false": the checkbox tag helper reads
/// the posted value again when the form is shown with its messages, and would fail on a value that is no boolean (QA-01).
/// </summary>
public sealed class FormBoolBinderProvider : IModelBinderProvider
{
    public IModelBinder? GetBinder(ModelBinderProviderContext context) =>
        context.Metadata.ModelType == typeof(bool) && (context.BindingInfo.BindingSource is null || context.BindingInfo.BindingSource.CanAcceptDataFrom(BindingSource.Form)
            || context.BindingInfo.BindingSource.CanAcceptDataFrom(BindingSource.Query)) ? new FormBoolBinder() : null;

    private sealed class FormBoolBinder : IModelBinder
    {
        public Task BindModelAsync(ModelBindingContext context)
        {
            var result = context.ValueProvider.GetValue(context.ModelName);
            if (result == ValueProviderResult.None) return Task.CompletedTask;
            bool? value = result.FirstValue?.Trim().ToLowerInvariant() switch { "true" or "on" => true, "false" or "off" => false, _ => null };
            context.ModelState.SetModelValue(context.ModelName, new ValueProviderResult(value == true ? "true" : "false"));
            if (value is null) context.ModelState.TryAddModelError(context.ModelName, "Giá trị không hợp lệ.");
            else context.Result = ModelBindingResult.Success(value.Value);
            return Task.CompletedTask;
        }
    }
}

/// <summary>Every POST without a rate limit of its own gets the general one, also actions added later (QA-06).</summary>
public sealed class WriteRateLimitConvention : Microsoft.AspNetCore.Mvc.ApplicationModels.IActionModelConvention
{
    public void Apply(Microsoft.AspNetCore.Mvc.ApplicationModels.ActionModel action)
    {
        if (action.Attributes.Concat(action.Controller.Attributes).Any(item => item is Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute or Microsoft.AspNetCore.RateLimiting.DisableRateLimitingAttribute)) return;
        foreach (var selector in action.Selectors)
            if (selector.ActionConstraints.OfType<Microsoft.AspNetCore.Mvc.ActionConstraints.HttpMethodActionConstraint>().Any(item => item.HttpMethods.Contains("POST")))
                selector.EndpointMetadata.Add(new Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute("write"));
    }
}

/// <summary>
/// A form MVC cannot read (too large, too many fields) leaves the action's model null. Answer 400 before the action runs,
/// for every controller, instead of each action failing on a null model (FIX-06). Parameters declared nullable are the
/// action's own business, and JSON bodies are answered by their controllers.
/// A posted number, date or switch that cannot be read is refused too: it used to count as "not given", so "5p" extra
/// minutes granted all that was asked and a wrong due date gave a lesson without one (QA-13).
/// </summary>
public sealed class UnreadableFormFilter : IActionFilter
{
    public void OnActionExecuting(ActionExecutingContext context)
    {
        if (context.ModelState.IsValid) return;
        foreach (var parameter in context.ActionDescriptor.Parameters.OfType<ControllerParameterDescriptor>())
        {
            var type = parameter.ParameterType;
            if (HttpMethods.IsPost(context.HttpContext.Request.Method) && (type.IsValueType || type == typeof(List<int>))
                && context.ModelState.FindKeysWithPrefix(parameter.BindingInfo?.BinderModelName ?? parameter.Name).Any(entry => entry.Value?.Errors.Count > 0))
            {
                context.Result = new StatusCodeResult(StatusCodes.Status400BadRequest);
                return;
            }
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
