package publicnotes

import (
	"net/http"
	"strconv"

	"go.laravel.com/model"
	"go.laravel.com/web"

	"app/handlers/contracts"
	"app/models"
)

func loadPublicPage(r *web.Request, page int) ([]contracts.PublicNoteResponse, bool, error) {
	offset := (page - 1) * contracts.PerPage
	rows, err := model.Query[models.Note]().
		With("user").
		Where("visibility", "=", "public").
		OrderByDesc("id").
		Offset(offset).
		Limit(contracts.PerPage + 1).
		Get(r)
	if err != nil {
		return nil, false, err
	}

	hasMore := len(rows) > contracts.PerPage
	if hasMore {
		rows = rows[:contracts.PerPage]
	}

	data := make([]contracts.PublicNoteResponse, len(rows))
	for i, row := range rows {
		data[i] = contracts.ToPublicNote(row)
	}
	return data, hasMore, nil
}

func Home(r *web.Request) *web.Response {
	data, _, err := loadPublicPage(r, 1)
	if err != nil {
		return web.Fail(err)
	}
	return web.View("home", data)
}

func Index(r *web.Request) *web.Response {
	page, errRes := contracts.ParsePage(r)
	if errRes != nil {
		return errRes
	}
	data, hasMore, err := loadPublicPage(r, page)
	if err != nil {
		return web.Fail(err)
	}
	return web.JSON(contracts.PageResponse[contracts.PublicNoteResponse]{
		Data:    data,
		Page:    page,
		PerPage: contracts.PerPage,
		HasMore: hasMore,
	})
}

func Show(r *web.Request) *web.Response {
	id, err := strconv.ParseInt(r.PathValue("id"), 10, 64)
	if err != nil || id < 1 {
		return web.Abort(http.StatusNotFound)
	}

	rows, err := model.Query[models.Note]().
		With("user").
		Where("id", "=", id).
		Where("visibility", "=", "public").
		Limit(1).
		Get(r)
	if err != nil {
		return web.Fail(err)
	}
	if len(rows) == 0 {
		return web.Abort(http.StatusNotFound)
	}
	return web.JSON(contracts.ToPublicNote(rows[0]))
}
