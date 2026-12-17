-- Spoke lesson projection attribution: lessons.md is per repository, so the hub's
-- worker_lessons projection must carry the spoke's repository id (the snapshot sends it in
-- each serialized LessonRow). Additive; existing rows default to '' until the next snapshot.
ALTER TABLE worker_lessons ADD COLUMN repository_id TEXT NOT NULL DEFAULT '';
