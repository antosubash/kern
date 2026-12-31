using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Kern.Notes.Data;
using Kern.Notes.Models;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Kern.Notes.Handlers.Notes;

public static class NotesHandler
{
    private static readonly Func<NotesDbContext, long, int, int, IAsyncEnumerable<NoteResponse>> _indexQuery =
        EF.CompileAsyncQuery(
            static (NotesDbContext db, long userId, int skip, int take) => db.Notes
                .AsNoTracking()
                .Where(note => note.UserId == userId)
                .OrderByDescending(note => note.Id)
                .Skip(skip)
                .Take(take)
                .Select(note => new NoteResponse(
                    note.Id,
                    note.Title,
                    note.Body,
                    note.Visibility,
                    note.CreatedAt,
                    note.UpdatedAt)));

    private static readonly Func<NotesDbContext, long, long, Task<NoteResponse?>> _showQuery =
        EF.CompileAsyncQuery(
            static (NotesDbContext db, long id, long userId) => db.Notes
                .AsNoTracking()
                .Where(candidate => candidate.Id == id && candidate.UserId == userId)
                .Select(candidate => new NoteResponse(
                    candidate.Id,
                    candidate.Title,
                    candidate.Body,
                    candidate.Visibility,
                    candidate.CreatedAt,
                    candidate.UpdatedAt))
                .FirstOrDefault());

    public static async Task<Results<Ok<PageResponse<NoteResponse>>, UnauthorizedHttpResult>> Index(
        ClaimsPrincipal principal,
        NotesDbContext db,
        CancellationToken cancellationToken,
        [Range(1, Paging.MaxPage)] int page = 1)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (CurrentUser.GetId(principal) is not long userId)
        {
            return TypedResults.Unauthorized();
        }

        int take = Paging.PerPage + 1;
        List<NoteResponse> rows = new(take);
        await foreach (NoteResponse row in _indexQuery(db, userId, Paging.Skip(page), take).WithCancellation(cancellationToken))
        {
            rows.Add(row);
        }

        return TypedResults.Ok(Paging.ToPage(rows, page));
    }

    public static async Task<Results<Created<NoteResponse>, UnauthorizedHttpResult>> Store(
        CreateNoteRequest request,
        ClaimsPrincipal principal,
        NotesDbContext db,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (CurrentUser.GetId(principal) is not long userId)
        {
            return TypedResults.Unauthorized();
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        Note note = new()
        {
            UserId = userId,
            Title = request.Title.Trim(),
            Body = request.Body,
            Visibility = request.Visibility,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Notes.Add(note);
        await db.SaveChangesAsync(cancellationToken);

        return TypedResults.Created($"/api/notes/{note.Id}", ToResponse(note));
    }

    public static async Task<Results<Ok<NoteResponse>, NotFound, UnauthorizedHttpResult>> Show(
        long id,
        ClaimsPrincipal principal,
        NotesDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (CurrentUser.GetId(principal) is not long userId)
        {
            return TypedResults.Unauthorized();
        }

        NoteResponse? note = await _showQuery(db, id, userId);
        return note is null ? TypedResults.NotFound() : TypedResults.Ok(note);
    }

    public static async Task<Results<Ok<NoteResponse>, NotFound, UnauthorizedHttpResult>> Update(
        long id,
        PatchNoteRequest request,
        ClaimsPrincipal principal,
        NotesDbContext db,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(timeProvider);

        if (CurrentUser.GetId(principal) is not long userId)
        {
            return TypedResults.Unauthorized();
        }

        // Ownership is part of the lookup so another user's note is indistinguishable from a missing one.
        Note? note = await db.Notes.FirstOrDefaultAsync(
            candidate => candidate.Id == id && candidate.UserId == userId,
            cancellationToken);
        if (note is null)
        {
            return TypedResults.NotFound();
        }

        bool modified = false;
        if (request.Title.TryGetValue(out string? title))
        {
            note.Title = title.Trim();
            modified = true;
        }

        if (request.Body.TryGetValue(out string? body))
        {
            note.Body = body;
            modified = true;
        }

        if (request.Visibility.TryGetValue(out string? visibility))
        {
            note.Visibility = visibility;
            modified = true;
        }

        if (modified)
        {
            note.UpdatedAt = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        return TypedResults.Ok(ToResponse(note));
    }

    public static async Task<Results<NoContent, NotFound, UnauthorizedHttpResult>> Destroy(
        long id,
        ClaimsPrincipal principal,
        NotesDbContext db,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);

        if (CurrentUser.GetId(principal) is not long userId)
        {
            return TypedResults.Unauthorized();
        }

        int deleted = await db.Notes
            .Where(candidate => candidate.Id == id && candidate.UserId == userId)
            .ExecuteDeleteAsync(cancellationToken);

        return deleted == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
    }

    private static NoteResponse ToResponse(Note note) =>
        new(note.Id, note.Title, note.Body, note.Visibility, note.CreatedAt, note.UpdatedAt);
}
