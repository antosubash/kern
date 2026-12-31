using Kern.Notes.Components.Pages;
using Kern.Notes.Data;
using Kern.Notes.Handlers.PublicNotes;
using Kern.Notes.Models;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Kern.Notes.Handlers.Home;

public static class HomeHandler
{
    public static async Task<RazorComponentResult<HomePage>> Show(
        NotesDbContext db,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);

        List<PublicNoteResponse> notes = await PublicNotesHandler.LatestAsync(db, skip: 0, Paging.PerPage, cancellationToken);
        return new RazorComponentResult<HomePage>(new { Notes = notes });
    }
}
