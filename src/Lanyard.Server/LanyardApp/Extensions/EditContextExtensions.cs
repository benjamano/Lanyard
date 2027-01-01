using System.Linq.Expressions;
using Microsoft.AspNetCore.Components.Forms;

namespace Lanyard.App.Extensions;

public static class EditContextExtensions
{
    public static string? GetValidationMessage<T>(this EditContext editContext, Expression<Func<T>> accessor)
    {
        FieldIdentifier fieldId = FieldIdentifier.Create(accessor);
        return editContext.GetValidationMessages(fieldId).FirstOrDefault();
    }

    /// <summary>
    /// Shows an error from a service on the field it's about. It goes when that field is edited or
    /// the form is sent again, as a message left behind would stop the next submit.
    /// </summary>
    public static void ShowFieldError(this EditContext editContext, string fieldName, string message)
    {
        FieldIdentifier field = editContext.Field(fieldName);
        ValidationMessageStore messages = new(editContext);
        messages.Add(field, message);

        editContext.OnFieldChanged += FieldChanged;
        editContext.OnValidationRequested += ValidationRequested;
        editContext.NotifyValidationStateChanged();

        void FieldChanged(object? sender, FieldChangedEventArgs e)
        {
            if (e.FieldIdentifier.Equals(field))
            {
                Clear();
            }
        }

        void ValidationRequested(object? sender, ValidationRequestedEventArgs e) => Clear();

        void Clear()
        {
            editContext.OnFieldChanged -= FieldChanged;
            editContext.OnValidationRequested -= ValidationRequested;
            messages.Clear();
            editContext.NotifyValidationStateChanged();
        }
    }
}
