package routes

import (
	"net/http"

	"go.laravel.com/auth"
	"go.laravel.com/config"
	"go.laravel.com/routing"
	"go.laravel.com/web"

	authhandler "app/handlers/auth"
	"app/handlers/publicnotes"
)

func Web(route *routing.Router, cfg *config.Config) {
	route.Get("/", publicnotes.Home)

	route.Prefix("/api").Group(func(api *routing.Router) {
		api.Post("/login", authhandler.Login)

		api.Middleware(auth.Authenticate{}).Group(func(s *routing.Router) {
			s.Post("/logout", authhandler.Logout)
			s.Post("/tokens", authhandler.StoreToken)
		})
	})

	route.Fallback(func(*web.Request) *web.Response {
		return web.Abort(http.StatusNotFound)
	})
}
