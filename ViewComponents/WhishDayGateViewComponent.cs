using Biktal.WebMVC.Services;
using Microsoft.AspNetCore.Mvc;

namespace Biktal.WebMVC.ViewComponents;

public sealed class WhishDayGateViewModel
{
    public bool NeedsConfirmation { get; init; }
    public decimal BalanceUsd { get; init; }
    public decimal BalanceLbp { get; init; }
    public DateOnly? FromDate { get; init; }
}

public sealed class WhishDayGateViewComponent : ViewComponent
{
    private readonly WhishBalanceSessionStore _balances;

    public WhishDayGateViewComponent(WhishBalanceSessionStore balances)
    {
        _balances = balances;
    }

    public async Task<IViewComponentResult> InvokeAsync()
    {
        var snapshot = await _balances.GetSnapshotAsync(HttpContext.RequestAborted);
        if (snapshot.State != WhishBalanceState.NeedsDayConfirmation)
            return Content(string.Empty);

        return View(new WhishDayGateViewModel
        {
            NeedsConfirmation = true,
            BalanceUsd = snapshot.BalanceUsd,
            BalanceLbp = snapshot.BalanceLbp,
            FromDate = snapshot.SessionDate
        });
    }
}
