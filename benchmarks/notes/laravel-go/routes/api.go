package routes

import (
	"go.laravel.com/auth"
	"go.laravel.com/config"
	"go.laravel.com/routing"
	"go.laravel.com/web"

	authhandler "app/handlers/auth"
	"app/handlers/notes"
	"app/handlers/publicnotes"
)

func API(route *routing.Router, cfg *config.Config) {
	route.Get("/health", func(*web.Request) *web.Response {
		return web.JSON(map[string]string{"status": "ok"})
	})

	route.Get("/public/notes", publicnotes.Index)
	route.Get("/public/notes/{id}", publicnotes.Show)

	route.Post("/register", authhandler.Register)

	route.Middleware(auth.Authenticate{}).Group(func(g *routing.Router) {
		g.Get("/me", authhandler.Me)
		g.Get("/notes", notes.Index)
		g.Post("/notes", notes.Store)
		g.Get("/notes/{id}", notes.Show)
		g.Patch("/notes/{id}", notes.Update)
		g.Delete("/notes/{id}", notes.Destroy)
	})
}
