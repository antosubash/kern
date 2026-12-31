package notes

import (
	"net/http"
	"strconv"
	"strings"

	"go.laravel.com/db"
	"go.laravel.com/model"
	"go.laravel.com/validation"
	"go.laravel.com/validation/rule"
	"go.laravel.com/web"

	"app/handlers/contracts"
	"app/handlers/strict"
	"app/models"
)

func parseID(r *web.Request) (int64, bool) {
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	return id, err == nil && id >= 1
}

func Index(r *web.Request) *web.Response {
	page, errRes := contracts.ParsePage(r)
	if errRes != nil {
		return errRes
	}
	user := models.CurrentUser(r)
	offset := (page - 1) * contracts.PerPage

	rows, err := model.Query[models.Note]().
		Where("user_id", "=", user.ID).
		OrderByDesc("id").
		Offset(offset).
		Limit(contracts.PerPage + 1).
		Get(r)
	if err != nil {
		return web.Fail(err)
	}

	hasMore := len(rows) > contracts.PerPage
	if hasMore {
		rows = rows[:contracts.PerPage]
	}

	data := make([]contracts.NoteResponse, len(rows))
	for i, row := range rows {
		data[i] = contracts.ToNote(row)
	}
	return web.JSON(contracts.PageResponse[contracts.NoteResponse]{
		Data:    data,
		Page:    page,
		PerPage: contracts.PerPage,
		HasMore: hasMore,
	})
}

func Show(r *web.Request) *web.Response {
	id, ok := parseID(r)
	if !ok {
		return web.Abort(http.StatusNotFound)
	}
	user := models.CurrentUser(r)
	rows, err := model.Query[models.Note]().
		Where("id", "=", id).
		Where("user_id", "=", user.ID).
		Limit(1).
		Get(r)
	if err != nil {
		return web.Fail(err)
	}
	if len(rows) == 0 {
		return web.Abort(http.StatusNotFound)
	}
	return web.JSON(contracts.ToNote(rows[0]))
}

type StoreForm struct {
	Title      string `json:"title"`
	Body       string `json:"body"`
	Visibility string `json:"visibility"`
}

func (f *StoreForm) Rules() validation.Rules {
	return validation.For(f,
		rule.Field(&f.Title, rule.Required, rule.Max(200)),
		rule.Field(&f.Body, rule.Max(10000)),
		rule.Field(&f.Visibility, rule.In("public", "private")),
	)
}

func Store(r *web.Request) *web.Response {
	if errRes := strict.RejectUnknown(r, "title", "body", "visibility"); errRes != nil {
		return errRes
	}
	form, err := r.Validate[StoreForm]()
	if err != nil {
		return web.Fail(err)
	}

	title := strings.TrimSpace(form.Title)
	if len(title) == 0 || len(title) > 200 {
		return web.JSON(map[string]any{
			"errors": map[string][]string{"title": {"The title field must be between 1 and 200 characters."}},
		}).WithStatus(http.StatusUnprocessableEntity)
	}

	visibility := form.Visibility
	if visibility == "" {
		visibility = "private"
	}

	user := models.CurrentUser(r)
	note := models.Note{
		UserID:     user.ID,
		Title:      title,
		Body:       form.Body,
		Visibility: visibility,
	}
	if err := model.Create(r, &note); err != nil {
		return web.Fail(err)
	}
	return web.Created(contracts.ToNote(note))
}

type UpdateForm struct {
	Title      validation.Sometimes[string] `json:"title"`
	Body       validation.Sometimes[string] `json:"body"`
	Visibility validation.Sometimes[string] `json:"visibility"`
}

func (f *UpdateForm) Rules() validation.Rules {
	return validation.For(f,
		rule.Field(&f.Title, rule.Required, rule.Max(200)),
		rule.Field(&f.Body, rule.Max(10000)),
		rule.Field(&f.Visibility, rule.Required, rule.In("public", "private")),
	)
}

func Update(r *web.Request) *web.Response {
	id, ok := parseID(r)
	if !ok {
		return web.Abort(http.StatusNotFound)
	}
	if errRes := strict.RejectUnknown(r, "title", "body", "visibility"); errRes != nil {
		return errRes
	}
	form, err := r.Validate[UpdateForm]()
	if err != nil {
		return web.Fail(err)
	}

	user := models.CurrentUser(r)
	rows, err := model.Query[models.Note]().
		Where("id", "=", id).
		Where("user_id", "=", user.ID).
		Limit(1).
		Get(r)
	if err != nil {
		return web.Fail(err)
	}
	if len(rows) == 0 {
		return web.Abort(http.StatusNotFound)
	}
	note := rows[0]

	values := db.Values{}
	if title, present := form.Title.Get(); present {
		trimmed := strings.TrimSpace(title)
		if len(trimmed) == 0 || len(trimmed) > 200 {
			return web.JSON(map[string]any{
				"errors": map[string][]string{"title": {"The title field must be between 1 and 200 characters."}},
			}).WithStatus(http.StatusUnprocessableEntity)
		}
		values["title"] = trimmed
	}
	if body, present := form.Body.Get(); present {
		values["body"] = body
	}
	if visibility, present := form.Visibility.Get(); present {
		values["visibility"] = visibility
	}

	if len(values) > 0 {
		if err := model.Update(r, &note, values); err != nil {
			return web.Fail(err)
		}
	}
	return web.JSON(contracts.ToNote(note))
}

func Destroy(r *web.Request) *web.Response {
	id, ok := parseID(r)
	if !ok {
		return web.Abort(http.StatusNotFound)
	}
	user := models.CurrentUser(r)
	rows, err := model.Query[models.Note]().
		Where("id", "=", id).
		Where("user_id", "=", user.ID).
		Limit(1).
		Get(r)
	if err != nil {
		return web.Fail(err)
	}
	if len(rows) == 0 {
		return web.Abort(http.StatusNotFound)
	}
	if err := model.Delete(r, &rows[0]); err != nil {
		return web.Fail(err)
	}
	return web.NoContent()
}
