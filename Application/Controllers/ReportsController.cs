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
            .Select(payment => payment.Amount);
        var unrecordedBalances = context.Sales
            .Where(sale => sale.AmountPaid > 0)
            .Select(sale => sale.AmountPaid - sale.Payments.Sum(payment => payment.Amount))
            .Where(balance => balance > 0);
        var undatedTotal = await copiedBalances.Concat(unrecordedBalances).SumAsync(cancellationToken);

        var payments = recorded.Select(payment =>
        {
            var localTime = TimeZoneInfo.ConvertTimeFromUtc(payment.PaidAt, StoreTimeZone);
            return new
            {
                payment.Id,
                payment.SaleId,
                payment.CustomerName,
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

        var byDay = payments.GroupBy(payment => payment.Date)
            .Select(group => new { Date = group.Key, Total = group.Sum(payment => payment.Amount) })
            .OrderBy(item => item.Date);

        return Ok(new
        {
            Total = payments.Sum(payment => payment.Amount),
            UndatedTotal = undatedTotal,
            ByMethod = byMethod,
            ByDay = byDay,
            Payments = payments,
        });
    }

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
