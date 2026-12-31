package auth

import (
	"net/http"
	"os"
	"strconv"
	"strings"

	"go.laravel.com/auth"
	"go.laravel.com/hash"
	"go.laravel.com/model"
	"go.laravel.com/rate"
	"go.laravel.com/validation"
	"go.laravel.com/validation/rule"
	"go.laravel.com/web"

	"app/handlers/contracts"
	"app/handlers/strict"
	"app/models"
)

type RegisterForm struct {
	Name     string `json:"name"`
	Email    string `json:"email" transform:"lowercase"`
	Password string `json:"password"`
}

func (f *RegisterForm) Rules() validation.Rules {
	return validation.For(f,
		rule.Field(&f.Name, rule.Required, rule.Max(100)),
		rule.Field(&f.Email, rule.Required, rule.Email, rule.Max(254), model.Unique[models.User]().IgnoreCase()),
		rule.Field(&f.Password, rule.Required, rule.Min(8), rule.Max(128)),
	)
}

func Register(r *web.Request) *web.Response {
	if errRes := strict.RejectUnknown(r, "name", "email", "password"); errRes != nil {
		return errRes
	}
	form, err := r.Validate[RegisterForm]()
	if err != nil {
		return web.Fail(err)
	}

	name := strings.TrimSpace(form.Name)
	if len(name) == 0 || len(name) > 100 {
		return web.JSON(map[string]any{
			"errors": map[string][]string{"name": {"The name field must be between 1 and 100 characters."}},
		}).WithStatus(http.StatusUnprocessableEntity)
	}

	hashed, err := hash.Make(r, form.Password)
	if err != nil {
		return web.Fail(err)
	}

	user := models.User{
		Name:     name,
		Email:    strings.ToLower(strings.TrimSpace(form.Email)),
		Password: hashed,
	}
	if err := model.Create(r, &user); err != nil {
		return web.Fail(err)
	}

	return web.Created(contracts.ToUser(user))
}

type LoginForm struct {
	Email    string `json:"email" transform:"lowercase"`
	Password string `json:"password"`
}

func (f *LoginForm) Rules() validation.Rules {
	return validation.For(f,
		rule.Field(&f.Email, rule.Required),
		rule.Field(&f.Password, rule.Required),
	)
}

func loginThrottleLimit() rate.Limit {
	raw := os.Getenv("LOGIN_THROTTLE_PER_MINUTE")
	if raw == "" {
		return rate.PerMinute(5)
	}
	n, err := strconv.Atoi(raw)
	if err != nil || n < 1 {
		return rate.PerMinute(5)
	}
	return rate.PerMinute(n)
}

func Login(r *web.Request) *web.Response {
	if errRes := strict.RejectUnknown(r, "email", "password"); errRes != nil {
		return errRes
	}
	form, err := r.Validate[LoginForm]()
	if err != nil {
		return web.Fail(err)
	}

	email := strings.ToLower(strings.TrimSpace(form.Email))
	if err := auth.AttemptThrottled(r, email, form.Password, false, loginThrottleLimit()); err != nil {
		return web.Fail(err)
	}

	user := models.CurrentUser(r)
	return web.JSON(contracts.ToUser(*user))
}

func Me(r *web.Request) *web.Response {
	user := models.CurrentUser(r)
	return web.JSON(contracts.ToUser(*user))
}

func Logout(r *web.Request) *web.Response {
	if err := auth.Logout(r); err != nil {
		return web.Fail(err)
	}
	return web.NoContent()
}

type CreateTokenForm struct {
	Name string `json:"name"`
}

func (f *CreateTokenForm) Rules() validation.Rules {
	return validation.For(f,
		rule.Field(&f.Name, rule.Required, rule.Max(100)),
	)
}

func StoreToken(r *web.Request) *web.Response {
	if errRes := strict.RejectUnknown(r, "name"); errRes != nil {
		return errRes
	}
	form, err := r.Validate[CreateTokenForm]()
	if err != nil {
		return web.Fail(err)
	}

	name := strings.TrimSpace(form.Name)
	if len(name) == 0 || len(name) > 100 {
		return web.JSON(map[string]any{
			"errors": map[string][]string{"name": {"The name field must be between 1 and 100 characters."}},
		}).WithStatus(http.StatusUnprocessableEntity)
	}

	user := models.CurrentUser(r)
	token, err := auth.CreateToken(r, user, name)
	if err != nil {
		return web.Fail(err)
	}

	return web.Created(map[string]string{"token": token.PlainText()})
}
