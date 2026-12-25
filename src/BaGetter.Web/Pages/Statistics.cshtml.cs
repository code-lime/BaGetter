using BaGetter.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace BaGetter.Web;

public class StatisticsModel(IOptionsSnapshot<StatisticsOptions> options) : PageModel
{
    public IActionResult OnGet()
    {
        if (!options.Value.EnableStatisticsPage) return NotFound();

        return Page();
    }
}
