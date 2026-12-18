using Summa.Fiscal.Domain.Invoices;

namespace Summa.Fiscal.Application.Invoices;

public static class FiscalItemNameRules
{
    public const int MaximumLength = 50;

    public static FiscalValidationResult Validate(IReadOnlyCollection<FiscalInvoiceItem> items)
    {
        var errors = new List<FiscalValidationError>();
        var index = 0;
        foreach (var item in items)
        {
            var field = $"items[{index}].name";
            if (string.IsNullOrWhiteSpace(item.Name))
                errors.Add(new("ITEM_NAME_REQUIRED", field, "Naziv stavke je obavezan."));
            // Match the string length used by the .NET XSD String50SType validator.
            else if (item.Name.Length > MaximumLength)
                errors.Add(new("ITEM_NAME_TOO_LONG", field,
                    $"Naziv stavke za fiskalizaciju može imati najviše {MaximumLength} znakova, uključujući razmake."));
            index++;
        }
        return errors.Count == 0 ? FiscalValidationResult.Success : new(errors);
    }
}
