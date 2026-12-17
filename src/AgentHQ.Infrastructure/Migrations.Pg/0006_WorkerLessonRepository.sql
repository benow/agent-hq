-- PostgreSQL twin of Migrations/0008_WorkerLessonRepository.sql: per-repository attribution
-- for the spoke lesson projection (lessons.md is per repository). Additive; existing rows
-- default to '' until the spoke's next snapshot.
ALTER TABLE worker_lessons ADD COLUMN IF NOT EXISTS repository_id TEXT NOT NULL DEFAULT '';
