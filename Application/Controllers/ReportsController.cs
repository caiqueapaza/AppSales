using System.Globalization;
using APISales.Context;
using APISales.Domain.Sales;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace APISales.Application.Controllers;

[ApiController]
[Route("[controller]")]
[Authorize(Roles = "ADM")]
public class ReportsController(AppDbContext context) : ControllerBase
{
    private static readonly TimeZoneInfo StoreTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    [HttpGet("receipts")]
    public async Task<IActionResult> GetReceipts(DateOnly? from, DateOnly? to, CancellationToken cancellationToken)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, StoreTimeZone));
        var start = from ?? to ?? today;
        var end = to ?? start;
        if (end < start || end == DateOnly.MaxValue)
            return BadRequest("Informe um período válido.");

        var startUtc = ToUtcMidnight(start);
        var endUtc = ToUtcMidnight(end.AddDays(1));
        var recorded = await context.SalePayments
            .AsNoTracking()
            .Where(payment => payment.PaidAt >= startUtc && payment.PaidAt < endUtc &&
                payment.Note != SalePayment.UndatedBalanceNote)
            .OrderByDescending(payment => payment.PaidAt)
            .ThenByDescending(payment => payment.Id)
            .Select(payment => new
            {
                payment.Id,
                payment.SaleId,
                payment.Amount,
                payment.Method,
                payment.PaidAt,
                CustomerName = payment.Sale!.Customer!.Name,
            })
            .ToListAsync(cancellationToken);

        // Balances copied into the history and amounts edited without a payment
        // record have no reliable receipt date.
        var copiedBalances = context.SalePayments
            .Where(payment => payment.Note == SalePayment.UndatedBalanceNote)
            .Select(payment => new
            {
                payment.SaleId,
                payment.Amount,
                Reason = "copiedBalance",
            });
        var unrecordedBalances = context.Sales
            .Where(sale => sale.AmountPaid > 0)
            .Select(sale => new
            {
                SaleId = sale.Id,
                Amount = sale.AmountPaid - sale.Payments.Sum(payment => payment.Amount),
                Reason = "noPaymentRecord",
            })
            .Where(balance => balance.Amount > 0);
        var undatedBalances = await copiedBalances.Concat(unrecordedBalances)
            .GroupBy(balance => new { balance.SaleId, balance.Reason })
            .Select(group => new { group.Key.SaleId, group.Key.Reason, Amount = group.Sum(balance => balance.Amount) })
            .OrderBy(balance => balance.SaleId)
            .ThenBy(balance => balance.Reason)
            .ToListAsync(cancellationToken);

        var saleIds = recorded.Select(payment => payment.SaleId).Distinct().ToArray();
        var executorWeights = await LoadExecutorWeights(saleIds, cancellationToken);
        var payments = recorded.Select(payment =>
        {
            var allocations = AllocatePayment(payment.Amount, executorWeights.GetValueOrDefault(payment.SaleId) ?? []);
            var singleExecutor = allocations.Count == 1 ? allocations[0] : null;
            var localTime = TimeZoneInfo.ConvertTimeFromUtc(payment.PaidAt, StoreTimeZone);
            return new
            {
                payment.Id,
                payment.SaleId,
                payment.CustomerName,
                EmployeeId = singleExecutor?.EmployeeId,
                EmployeeName = singleExecutor?.EmployeeName,
                EmployeeAllocations = allocations,
                payment.Amount,
                Method = NormalizeMethod(payment.Method),
                Date = DateOnly.FromDateTime(localTime),
                Time = localTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            };
        }).ToList();

        var byMethod = payments.GroupBy(payment => payment.Method)
            .Select(group => new { Method = group.Key, Total = group.Sum(payment => payment.Amount) })
            .OrderByDescending(item => item.Total)
            .ThenBy(item => item.Method);

        var byEmployee = payments.SelectMany(payment => payment.EmployeeAllocations)
            .GroupBy(allocation => new { allocation.EmployeeId, allocation.EmployeeName })
            .Select(group => new { group.Key.EmployeeId, group.Key.EmployeeName, Total = group.Sum(allocation => allocation.Amount) })
            .OrderByDescending(item => item.Total)
            .ThenBy(item => item.EmployeeName);

        var byDay = payments.GroupBy(payment => payment.Date)
            .Select(group => new { Date = group.Key, Total = group.Sum(payment => payment.Amount) })
            .OrderBy(item => item.Date);

        return Ok(new
        {
            Total = payments.Sum(payment => payment.Amount),
            UndatedTotal = undatedBalances.Sum(balance => balance.Amount),
            UndatedBalances = undatedBalances,
            ByMethod = byMethod,
            ByEmployee = byEmployee,
            ByDay = byDay,
            Payments = payments,
        });
    }

    private async Task<Dictionary<int, List<ExecutorWeight>>> LoadExecutorWeights(int[] saleIds, CancellationToken cancellationToken)
    {
        if (saleIds.Length == 0)
            return [];

        var services = await context.SaleEntryItemServices
            .Where(service => saleIds.Contains(service.SaleEntryItem!.SaleId))
            .Select(service => new ReceiptLine(
                service.SaleEntryItem!.SaleId,
                service.ItemStatus == "Canceled" ? null : service.ExecutorEmployeeId,
                service.ItemStatus == "Canceled" || service.ExecutorEmployee == null ? null : service.ExecutorEmployee.Name,
                service.UnitPrice * service.Quantity))
            .ToListAsync(cancellationToken);

        // Older orders can store their services alongside the products.
        var items = await context.SaleItens
            .Where(item => saleIds.Contains(item.SaleId))
            .Select(item => new ReceiptLine(
                item.SaleId,
                item.ServiceItemId != null && item.ProductId == null && item.ItemStatus != "Canceled" ? item.ExecutorEmployeeId : null,
                item.ServiceItemId != null && item.ProductId == null && item.ItemStatus != "Canceled" && item.ExecutorEmployee != null
                    ? item.ExecutorEmployee.Name : null,
                item.UnitPrice * item.Quantity))
            .ToListAsync(cancellationToken);

        return services.Concat(items)
            .Where(line => line.Amount > 0)
            .GroupBy(line => line.SaleId)
            .ToDictionary(
                sale => sale.Key,
                sale => sale.GroupBy(line => new { line.EmployeeId, line.EmployeeName })
                    .Select(group => new ExecutorWeight(group.Key.EmployeeId, group.Key.EmployeeName, group.Sum(line => line.Amount)))
                    .ToList());
    }

    private static List<EmployeeAllocation> AllocatePayment(decimal amount, List<ExecutorWeight> weights)
    {
        if (weights.Count == 0)
            return [new EmployeeAllocation(null, null, amount)];

        var cents = Math.Abs(amount) * 100;
        var totalWeight = weights.Sum(weight => weight.Amount);
        var shares = weights.Select(weight =>
        {
            var exactCents = cents * weight.Amount / totalWeight;
            var wholeCents = decimal.Floor(exactCents);
            return new { Weight = weight, WholeCents = wholeCents, Remainder = exactCents - wholeCents };
        })
            .OrderByDescending(share => share.Remainder)
            .ThenBy(share => share.Weight.EmployeeId is null)
            .ThenBy(share => share.Weight.EmployeeId)
            .ToList();

        // Give leftover cents to the largest fractions so the payment total is exact.
        var remaining = cents - shares.Sum(share => share.WholeCents);
        return shares.Select((share, index) => new EmployeeAllocation(
                share.Weight.EmployeeId,
                share.Weight.EmployeeName,
                Math.Sign(amount) * (share.WholeCents + (index < remaining ? 1 : 0)) / 100))
            .Where(allocation => allocation.Amount != 0)
            .ToList();
    }

    private sealed record ReceiptLine(int SaleId, int? EmployeeId, string? EmployeeName, decimal Amount);
    private sealed record ExecutorWeight(int? EmployeeId, string? EmployeeName, decimal Amount);
    private sealed record EmployeeAllocation(int? EmployeeId, string? EmployeeName, decimal Amount);

    private static DateTime ToUtcMidnight(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        while (StoreTimeZone.IsInvalidTime(local))
            local = local.AddMinutes(1);

        if (StoreTimeZone.IsAmbiguousTime(local))
            return new DateTimeOffset(local, StoreTimeZone.GetAmbiguousTimeOffsets(local).Max()).UtcDateTime;

        return TimeZoneInfo.ConvertTimeToUtc(local, StoreTimeZone);
    }

    private static string NormalizeMethod(string method) => method.Trim().ToUpperInvariant() switch
    {
        "PIX" => "Pix",
        "DINHEIRO" => "Dinheiro",
        "DEBITO" or "DÉBITO" => "Débito",
        "CREDITO" or "CRÉDITO" => "Crédito",
        "" => "Não informado",
        _ => method.Trim(),
    };
}
