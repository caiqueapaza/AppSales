using APISales.Domain.Sales;

namespace APISales.Application.Services
{
    internal static class ReceiptServiceText
    {
        public static string? FormatQuantity(SaleEntryItemService service)
            => service.Quantity > 1 ? $"Quantidade: {service.Quantity}" : null;

        public static string FormatOrderHeading(Sale sale, string title)
        {
            var names = (sale.EntryItems ?? Array.Empty<SaleEntryItem>())
                .SelectMany(item => item.Services ?? Array.Empty<SaleEntryItemService>())
                .Select(service => service.ExecutorEmployee?.Name?.Trim())
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var responsible = string.Join(" / ", names);
            var heading = $"{title} #{sale.Id}";

            return responsible.Length == 0 ? heading : $"{heading} - {responsible}";
        }

        public static string FormatDescription(SaleEntryItemService service)
            => string.Join(" | ", (service.RepairDescription ?? string.Empty)
                .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase));
    }
}
