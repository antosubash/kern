using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Notes.MinimalApi.Auth;
using Notes.MinimalApi.Contracts;
using Notes.MinimalApi.Data;
using Notes.MinimalApi.Pages;

namespace Notes.MinimalApi.Endpoints;

public static class NoteEndpoints
{
    public const int PerPage = 20;

    public static void MapNoteEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/health", () => TypedResults.Ok(new HealthResponse("ok")));
        app.MapGet("/", HomeAsync);

        var pub = app.MapGroup("/api/public/notes");
        pub.MapGet("/", PublicListAsync);
        pub.MapGet("/{id:long}", PublicShowAsync);

        var notes = app.MapGroup("/api/notes").RequireAuthorization();
        notes.MapGet("/", ListAsync);
        notes.MapPost("/", CreateAsync);
        notes.MapGet("/{id:long}", ShowAsync);
        notes.MapPatch("/{id:long}", PatchAsync);
        notes.MapDelete("/{id:long}", DeleteAsync);
    }

    private static async Task<RazorComponentResult<HomePage>> HomeAsync(NotesDbContext db, CancellationToken ct)
    {
        var page = await PublicPageAsync(db, 1, ct);
        return new RazorComponentResult<HomePage>(new { Notes = page.Data });
    }

    private static async Task<Ok<PageResponse<PublicNoteResponse>>> PublicListAsync(
        NotesDbContext db, CancellationToken ct, [Range(1, 10_000)] int page = 1) =>
        TypedResults.Ok(await PublicPageAsync(db, page, ct));

    private static async Task<PageResponse<PublicNoteResponse>> PublicPageAsync(NotesDbContext db, int page, CancellationToken ct)
    {
        var rows = await db.Notes
            .AsNoTracking()
            .Where(n => n.Visibility == NoteRules.Public)
            .OrderByDescending(n => n.Id)
            .Skip((page - 1) * PerPage)
            .Take(PerPage + 1)
            .Select(n => new PublicNoteResponse(n.Id, n.Title, n.Body, new AuthorResponse(n.User!.Id, n.User.Name), n.CreatedAt))
            .ToListAsync(ct);
        return ToPage(rows, page);
    }

    private static async Task<Results<Ok<PublicNoteResponse>, NotFound>> PublicShowAsync(long id, NotesDbContext db, CancellationToken ct)
    {
        var note = await db.Notes
            .AsNoTracking()
            .Where(n => n.Id == id && n.Visibility == NoteRules.Public)
            .Select(n => new PublicNoteResponse(n.Id, n.Title, n.Body, new AuthorResponse(n.User!.Id, n.User.Name), n.CreatedAt))
            .FirstOrDefaultAsync(ct);
        return note is null ? TypedResults.NotFound() : TypedResults.Ok(note);
    }

    private static async Task<Ok<PageResponse<NoteResponse>>> ListAsync(
        ClaimsPrincipal user, NotesDbContext db, CancellationToken ct, [Range(1, 10_000)] int page = 1)
    {
        var userId = user.Id();
        var rows = await db.Notes
            .AsNoTracking()
            .Where(n => n.UserId == userId)
            .OrderByDescending(n => n.Id)
            .Skip((page - 1) * PerPage)
            .Take(PerPage + 1)
            .Select(n => new NoteResponse(n.Id, n.Title, n.Body, n.Visibility, n.CreatedAt, n.UpdatedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(ToPage(rows, page));
    }

    private static async Task<Created<NoteResponse>> CreateAsync(
        CreateNoteRequest request, ClaimsPrincipal user, NotesDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var now = Clock.Now(clock);
        var note = new Note
        {
            UserId = user.Id(),
            Title = request.Title!.Trim(),
            Body = request.Body ?? "",
            Visibility = request.Visibility ?? NoteRules.Private,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Notes.Add(note);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/notes/{note.Id}", ToResponse(note));
    }

    private static async Task<Results<Ok<NoteResponse>, NotFound>> ShowAsync(
        long id, ClaimsPrincipal user, NotesDbContext db, CancellationToken ct)
    {
        var userId = user.Id();
        var note = await db.Notes
            .AsNoTracking()
            .Where(n => n.Id == id && n.UserId == userId)
            .Select(n => new NoteResponse(n.Id, n.Title, n.Body, n.Visibility, n.CreatedAt, n.UpdatedAt))
            .FirstOrDefaultAsync(ct);
        return note is null ? TypedResults.NotFound() : TypedResults.Ok(note);
    }

    private static async Task<Results<Ok<NoteResponse>, NotFound>> PatchAsync(
        long id, PatchNoteRequest request, ClaimsPrincipal user, NotesDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var userId = user.Id();
        var note = await db.Notes.FirstOrDefaultAsync(n => n.Id == id && n.UserId == userId, ct);
        if (note is null)
        {
            return TypedResults.NotFound();
        }

        if (request.Title.HasValue || request.Body.HasValue || request.Visibility.HasValue)
        {
            note.Title = request.Title.HasValue ? request.Title.Value!.Trim() : note.Title;
            note.Body = request.Body.HasValue ? request.Body.Value! : note.Body;
            note.Visibility = request.Visibility.HasValue ? request.Visibility.Value! : note.Visibility;
            note.UpdatedAt = Clock.Now(clock);
            await db.SaveChangesAsync(ct);
        }

        return TypedResults.Ok(ToResponse(note));
    }

    private static async Task<Results<NoContent, NotFound>> DeleteAsync(
        long id, ClaimsPrincipal user, NotesDbContext db, CancellationToken ct)
    {
        var userId = user.Id();
        var deleted = await db.Notes.Where(n => n.Id == id && n.UserId == userId).ExecuteDeleteAsync(ct);
        return deleted == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
    }

    private static NoteResponse ToResponse(Note n) => new(n.Id, n.Title, n.Body, n.Visibility, n.CreatedAt, n.UpdatedAt);

    private static PageResponse<T> ToPage<T>(List<T> rows, int page)
    {
        var hasMore = rows.Count > PerPage;
        if (hasMore)
        {
            rows.RemoveAt(PerPage);
        }

        return new PageResponse<T>(rows, page, PerPage, hasMore);
    }
}
