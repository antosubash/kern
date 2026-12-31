package migrations

import (
	"context"

	"go.laravel.com/db"
	"go.laravel.com/schema"
)

func createNotesTable(ctx context.Context) error {
	if err := schema.Create(ctx, "notes", func(table *schema.Blueprint) {
		table.ID()
		table.ForeignID("user_id").Constrained().CascadeOnDelete()
		table.String("title").Length(200)
		table.Text("body").Default("")
		table.String("visibility").Length(10).Default("private")
		table.Timestamps()
	}); err != nil {
		return err
	}

	if _, err := db.Exec(ctx, `ALTER TABLE notes ADD CONSTRAINT notes_visibility_check CHECK (visibility IN ('public','private'))`); err != nil {
		return err
	}
	if _, err := db.Exec(ctx, `CREATE INDEX notes_user_id_id_index ON notes (user_id, id DESC)`); err != nil {
		return err
	}
	_, err := db.Exec(ctx, `CREATE INDEX notes_public_id_index ON notes (id DESC) WHERE visibility = 'public'`)
	return err
}
