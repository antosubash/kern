package contracts

import (
	"net/http"
	"strconv"
	"time"

	"go.laravel.com/web"

	"app/models"
)

const PerPage = 20

type UserResponse struct {
	ID    int64  `json:"id"`
	Name  string `json:"name"`
	Email string `json:"email"`
}

func ToUser(u models.User) UserResponse {
	return UserResponse{ID: u.ID, Name: u.Name, Email: u.Email}
}

type NoteResponse struct {
	ID         int64     `json:"id"`
	Title      string    `json:"title"`
	Body       string    `json:"body"`
	Visibility string    `json:"visibility"`
	CreatedAt  time.Time `json:"created_at"`
	UpdatedAt  time.Time `json:"updated_at"`
}

func ToNote(n models.Note) NoteResponse {
	return NoteResponse{
		ID:         n.ID,
		Title:      n.Title,
		Body:       n.Body,
		Visibility: n.Visibility,
		CreatedAt:  n.CreatedAt,
		UpdatedAt:  n.UpdatedAt,
	}
}

type AuthorResponse struct {
	ID   int64  `json:"id"`
	Name string `json:"name"`
}

type PublicNoteResponse struct {
	ID        int64          `json:"id"`
	Title     string         `json:"title"`
	Body      string         `json:"body"`
	Author    AuthorResponse `json:"author"`
	CreatedAt time.Time      `json:"created_at"`
}

func ToPublicNote(n models.Note) PublicNoteResponse {
	var author AuthorResponse
	if n.User != nil {
		author = AuthorResponse{ID: n.User.ID, Name: n.User.Name}
	}
	return PublicNoteResponse{
		ID:        n.ID,
		Title:     n.Title,
		Body:      n.Body,
		Author:    author,
		CreatedAt: n.CreatedAt,
	}
}

type PageResponse[T any] struct {
	Data    []T  `json:"data"`
	Page    int  `json:"page"`
	PerPage int  `json:"per_page"`
	HasMore bool `json:"has_more"`
}

func ParsePage(r *web.Request) (int, *web.Response) {
	raw := r.URL.Query().Get("page")
	if raw == "" {
		return 1, nil
	}
	page, err := strconv.Atoi(raw)
	if err != nil || page < 1 || page > 10000 {
		return 0, web.JSON(map[string]any{
			"message": "The page field must be an integer between 1 and 10000.",
			"errors":  map[string][]string{"page": {"The page field must be an integer between 1 and 10000."}},
		}).WithStatus(http.StatusUnprocessableEntity)
	}
	return page, nil
}
