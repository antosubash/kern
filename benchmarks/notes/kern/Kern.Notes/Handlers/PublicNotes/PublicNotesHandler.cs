using System.ComponentModel.DataAnnotations;
using Kern.Notes.Data;
using Kern.Notes.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Kern.Notes.Handlers.PublicNotes;

public static class PublicNotesHandler
{
    private static readonly Func<NotesDbContext, long, Task<PublicNoteResponse?>> _showQuery =
        EF.CompileAsyncQuery(
            static (NotesDbContext db, long id) => db.Notes
                .AsNoTracking()
                .Where(candidate => candidate.Id == id && candidate.Visibility == NoteVisibility.Public)
                .Select(note => new PublicNoteResponse(
                    note.Id,
                    note.Title,
                    note.Body,
                    new AuthorResponse(note.User!.Id, note.User.Name),
                    note.CreatedAt))
                .FirstOrDefault());

    private static readonly Func<NotesDbContext, int, int, IAsyncEnumerable<PublicNoteResponse>> _latestQuery =
        EF.CompileAsyncQuery(
            static (NotesDbContext db, int skip, int take) => db.Notes
                .AsNoTracking()
                .Where(note => note.Visibility == NoteVisibility.Public)
                .OrderByDescending(note => note.Id)
                .Skip(skip)
                .Take(take)
                .Select(note => new PublicNoteResponse(
                    note.Id,
                    note.Title,
                    note.Body,
                    new AuthorResponse(note.User!.Id, note.User.Name),
                    note.CreatedAt)));

    public static async Task<Ok<PageResponse<PublicNoteResponse>>> Index(
        NotesDbContext db,
        CancellationToken cancellationToken,
        [Range(1, Paging.MaxPage)] int page = 1)
    {
        ArgumentNullException.ThrowIfNull(db);

        List<PublicNoteResponse> rows = await LatestAsync(db, Paging.Skip(page), Paging.PerPage + 1, cancellationToken);
        return TypedResults.Ok(Paging.ToPage(rows, page));
    }

    public static async Task<Results<Ok<PublicNoteResponse>, NotFound>> Show(
        long id,
        NotesDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        PublicNoteResponse? note = await _showQuery(db, id);
        return note is null ? TypedResults.NotFound() : TypedResults.Ok(note);
    }

    // Shared with the server-rendered home page so both always show the same notes.
    internal static async Task<List<PublicNoteResponse>> LatestAsync(
        NotesDbContext db,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        List<PublicNoteResponse> rows = new(take);
        await foreach (PublicNoteResponse row in _latestQuery(db, skip, take).WithCancellation(cancellationToken))
        {
            rows.Add(row);
        }

        return rows;
    }
}
