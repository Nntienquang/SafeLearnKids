"""Regression checks for the bug backlog (MASTER_BUG_BACKLOG.md), batch 4: the items finished last, on real SQL.

BUG-042 lesson progress counted in parts (parts added after the end, lessons of more than 100 parts),
BUG-037 a quiz time limit changed during an attempt, BUG-017 a child's video answers outlive the question's place in the video,
BUG-048 missing foreign keys and consents deleted with their child, BUG-052 a cap on family lesson parts,
BUG-062 YouTube channel and website addresses, BUG-064 a password reset ends an old lockout.
Uses the existing smoke harness, disposable UUID accounts and private email pickup. Build first. Removes everything it creates.
"""

import importlib.util
import json
from pathlib import Path
import re
import sys
import tempfile
import urllib.parse
import urllib.request
import uuid


sys.dont_write_bytecode = True
family_spec = importlib.util.spec_from_file_location("family_smoke", Path(__file__).with_name("smoke-family.py"))
family = importlib.util.module_from_spec(family_spec)
family_spec.loader.exec_module(family)
smoke = family.smoke
check, sql = smoke.check, smoke.sql
form, register, add_child, lesson_form, lesson_id, question = family.form, family.register, family.add_child, family.lesson_form, family.lesson_id, family.question

RUN = uuid.uuid4().hex
OWNER = f"sql-smoke-b4-owner-{RUN}@example.invalid"
ADMIN = f"sql-smoke-b4-admin-{RUN}@example.invalid"
family.PASSWORD = PASSWORD = f"B4Test1{RUN}"
CODE = f"BF{RUN[:8].upper()}"
family.KEY = KEY = CODE.lower()
TAG = RUN[:6]
# "z" and "q" are not hex digits, so these ids never match part of an e-mail built from RUN on a page.
VIDEO = f"z{RUN[1:11]}"
CHANNEL = "UC" + "q" + RUN[:21]
SITE = f"https://truong-{TAG}.example.vn/bai"


def reading(n):
    return [("Kind", "Reading"), ("Title", f"Phan {n}"), ("Body", f"Noi dung phan {n}")]


def activity(lesson, kid, column):
    return sql(f"SELECT {column} FROM dbo.LessonActivities WHERE LessonId={lesson} AND ChildProfileId={kid};")


def checks(url, directory):
    with smoke.running_app(url, directory):
        register(directory, url, OWNER, "Backlog four owner")
        register(directory, url, ADMIN, "Backlog four admin")
        admin_id = sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{ADMIN}';")
        sql(f"DELETE FROM dbo.UserRoles WHERE UserId=N'{admin_id}';")
        sql(f"INSERT dbo.UserRoles(UserId, RoleId) SELECT N'{admin_id}', Id FROM dbo.Roles WHERE NormalizedName=N'ADMIN';")
        sql(f"INSERT dbo.Subjects(Code, Name, IconKey, ColorKey, SortOrder, IsActive) VALUES (N'{CODE}', N'Mon dot bon {TAG}', N'star', N'blue', 93, 1);")
        sql(f"INSERT dbo.SubjectGrades(SubjectId, GradeLevelId) SELECT s.Id, g.Id FROM dbo.Subjects s CROSS JOIN dbo.GradeLevels g WHERE s.Code=N'{CODE}' AND g.Level=2;")
        subject = sql(f"SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}';")

        owner, admin = smoke.Client(url), smoke.Client(url)
        for client, email in ((owner, OWNER), (admin, ADMIN)):
            check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in")
        kid = add_child(owner, "Be Dot Bon")
        owner = smoke.Devices(owner)

        # ---------- schema (BUG-048, BUG-017) ----------
        fks = sql("SELECT STRING_AGG(name, N',') FROM sys.foreign_keys WHERE name IN (N'FK_UserConsents_ChildProfiles', N'FK_CheckpointAnswers_Questions');")
        check("FK_UserConsents_ChildProfiles" in fks and "FK_CheckpointAnswers_Questions" in fks, "BUG-048 the missing foreign keys exist")
        check(sql("SELECT delete_referential_action_desc FROM sys.foreign_keys WHERE name = N'FK_CheckpointAnswers_VideoCheckpoints';") == "SET_NULL"
              and sql("SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.CheckpointAnswers') AND name = N'VideoCheckpointId';") == "1",
              "BUG-017 removing a video question clears the answer's link instead of deleting the answer")
        check(sql("SELECT has_filter FROM sys.indexes WHERE name = N'UX_CheckpointAnswers_Child_Checkpoint';") == "1", "BUG-017 the one-answer-per-question index ignores kept answers")
        check(sql("SELECT COUNT(*) FROM sys.columns WHERE (object_id = OBJECT_ID(N'dbo.LessonActivities') AND name = N'PartsCompleted') "
                  "OR (object_id = OBJECT_ID(N'dbo.QuizAttempts') AND name = N'TimeLimitAtStart');") == "2", "BUG-042/037 the new columns exist")

        # ---------- BUG-042: a part added after the child reached the end ----------
        title = f"Bai hai phan {TAG}"
        form(owner, "/family-lessons/new", "/family-lessons/new", lesson_form(subject, title))
        lesson = lesson_id(title)
        editor = f"/family-lessons/{lesson}"
        form(owner, editor, f"{editor}/contents", reading(1))
        form(owner, editor, f"{editor}/contents", reading(2))
        form(owner, editor, editor, lesson_form(subject, title, status="Published"))
        form(owner, "/kids-picker", f"/kids-picker/{kid}")
        page = f"/kids-lesson?id={lesson}"
        check("Phần 1/2" in owner.request(page)[2], "the child starts on part 1 of 2")
        form(owner, page, f"/kids-lesson/{lesson}/next")
        check(activity(lesson, kid, "CONCAT(PartsCompleted, N'|', ProgressPercent)") == "1|50", "BUG-042 one part done is stored as a part count (1 of 2, 50%)")
        form(owner, page, f"/kids-lesson/{lesson}/next")
        check(activity(lesson, kid, "CONCAT(PartsCompleted, N'|', ProgressPercent, N'|', Status)") == "2|100|Started", "both parts done: 100%, not completed yet")
        form(owner, editor, f"{editor}/contents", reading(3))
        body = owner.request(page)[2]
        check("Phần 3/3" in body and activity(lesson, kid, "ProgressPercent") == "67", "BUG-042 a part added later opens next, and the shown percent follows (2 of 3)")
        form(owner, page, f"/kids-lesson/{lesson}/complete")
        check(activity(lesson, kid, "Status") == "Started", "BUG-042 the lesson cannot be completed before the new part is learned")
        form(owner, page, f"/kids-lesson/{lesson}/next")
        form(owner, page, f"/kids-lesson/{lesson}/complete")
        check(activity(lesson, kid, "CONCAT(PartsCompleted, N'|', ProgressPercent, N'|', Status)") == "3|100|Completed", "BUG-042 after the new part the lesson completes")
        form(owner, page, f"/kids-lesson/{lesson}/next")
        check(activity(lesson, kid, "CONCAT(PartsCompleted, N'|', Status)") == "3|Completed", "a finished lesson does not move on or reopen")

        # ---------- BUG-042: more parts than percent steps, and the parts cap (BUG-052) ----------
        long_title = f"Bai dai {TAG}"
        form(owner, "/family-lessons/new", "/family-lessons/new", lesson_form(subject, long_title))
        long_lesson = lesson_id(long_title)
        long_editor = f"/family-lessons/{long_lesson}"
        form(owner, long_editor, f"{long_editor}/contents", reading(1))
        sql("WITH n AS (SELECT TOP 204 ROW_NUMBER() OVER (ORDER BY (SELECT 1)) + 1 AS i FROM sys.all_objects) "
            f"INSERT dbo.LessonContents(LessonId, ContentKind, Title, Body, SortOrder) SELECT {long_lesson}, N'Reading', CONCAT(N'Phan ', i), CONCAT(N'Noi dung ', i), i FROM n;")
        form(owner, long_editor, long_editor, lesson_form(subject, long_title, status="Published"))
        long_page = f"/kids-lesson?id={long_lesson}"
        for _ in range(3):
            form(owner, long_page, f"/kids-lesson/{long_lesson}/next")
        check(activity(long_lesson, kid, "PartsCompleted") == "3" and "Phần 4/205" in owner.request(long_page)[2],
              "BUG-042 a lesson of 205 parts moves one part per step instead of sticking at 0%")
        check(int(activity(long_lesson, kid, "ProgressPercent")) >= 1, "BUG-042 its percentage shows that it started")
        form(owner, long_editor, f"{long_editor}/contents", reading(206))
        check(sql(f"SELECT COUNT(*) FROM dbo.LessonContents WHERE LessonId={long_lesson};") == "205", "BUG-052 a family lesson takes at most 40 parts")

        # ---------- BUG-037: the time limit fixed when the attempt started ----------
        form(owner, editor, f"{editor}/questions", question("Cau gio", ["Dung", "Sai"], 0))
        q_time = sql(f"SELECT Id FROM dbo.Questions WHERE LessonId={lesson} AND Text=N'Cau gio';")
        right = sql(f"SELECT Id FROM dbo.QuestionOptions WHERE QuestionId={q_time} AND IsCorrect=1;")
        sql("INSERT dbo.Quizzes(LessonId, Title, PassPercent, TimeLimitSec, ShuffleQuestions, Status, CreatedAt) "
            f"VALUES ({lesson}, N'Bai gio {TAG}', 50, 600, 0, N'Published', SYSUTCDATETIME());")
        quiz = sql(f"SELECT Id FROM dbo.Quizzes WHERE LessonId={lesson} AND Title=N'Bai gio {TAG}';")
        sql(f"INSERT dbo.QuizQuestions(QuizId, QuestionId, SortOrder, Points) VALUES ({quiz}, {q_time}, 1, 1);")
        quiz_page = f"/kids-quiz?id={quiz}"
        check(owner.request(quiz_page)[0] == 200, "the child opens the timed quiz")
        attempt = sql(f"SELECT Id FROM dbo.QuizAttempts WHERE QuizId={quiz} AND ChildProfileId={kid};")
        check(sql(f"SELECT TimeLimitAtStart FROM dbo.QuizAttempts WHERE Id={attempt};") == "600", "BUG-037 the attempt keeps the limit it started with")
        # Five minutes into a ten-minute attempt the limit is lowered to one minute.
        sql(f"UPDATE dbo.Quizzes SET TimeLimitSec=60 WHERE Id={quiz}; UPDATE dbo.QuizAttempts SET StartedAt=DATEADD(second, -300, SYSUTCDATETIME()) WHERE Id={attempt};")
        owner.request(quiz_page)
        check(sql(f"SELECT CONCAT(COUNT(*), N'|', SUM(CASE WHEN SubmittedAt IS NULL THEN 1 ELSE 0 END)) FROM dbo.QuizAttempts WHERE QuizId={quiz} AND ChildProfileId={kid};") == "1|1",
              "BUG-037 a lowered limit does not close the open attempt")
        form(owner, "/kids-home", f"/kids-quiz/{attempt}/submit", [(f"q{q_time}", right)])
        check(sql(f"SELECT CONCAT(CAST(ScorePercent AS int), N'|', CAST(Passed AS int)) FROM dbo.QuizAttempts WHERE Id={attempt};") == "100|1",
              "BUG-037 the answer counts: the attempt is graded on its own 10 minutes, not the new 1 minute")
        # A new attempt takes the new limit; past it the answers no longer count.
        owner.request(quiz_page)
        second = sql(f"SELECT Id FROM dbo.QuizAttempts WHERE QuizId={quiz} AND ChildProfileId={kid} AND SubmittedAt IS NULL;")
        check(sql(f"SELECT TimeLimitAtStart FROM dbo.QuizAttempts WHERE Id={second};") == "60", "a new attempt starts with the new limit")
        sql(f"UPDATE dbo.QuizAttempts SET StartedAt=DATEADD(second, -300, SYSUTCDATETIME()) WHERE Id={second};")
        form(owner, "/kids-home", f"/kids-quiz/{second}/submit", [(f"q{q_time}", right)])
        check(sql(f"SELECT CAST(ScorePercent AS int) FROM dbo.QuizAttempts WHERE Id={second};") == "0", "an attempt past its own limit is still graded as late")

        # ---------- BUG-017: answers stay when the question leaves the video ----------
        sql(f"INSERT dbo.SourceVideos(Platform, VideoId, Title, Status, DurationSec) VALUES (N'YouTube', N'{VIDEO}', N'Video dot bon {TAG}', N'Approved', 300);")
        video = sql(f"SELECT Id FROM dbo.SourceVideos WHERE VideoId=N'{VIDEO}';")
        v_title = f"Bai video {TAG}"
        form(owner, "/family-lessons/new", "/family-lessons/new", lesson_form(subject, v_title))
        v_lesson = lesson_id(v_title)
        v_editor = f"/family-lessons/{v_lesson}"
        form(owner, v_editor, f"{v_editor}/contents", [("Kind", "Video"), ("VideoId", video)])
        content = sql(f"SELECT Id FROM dbo.LessonContents WHERE LessonId={v_lesson};")
        form(owner, v_editor, f"{v_editor}/questions", question("Cau video", ["Dung", "Sai"], 0))
        q_video = sql(f"SELECT Id FROM dbo.Questions WHERE LessonId={v_lesson} AND Text=N'Cau video';")
        q_right = sql(f"SELECT Id FROM dbo.QuestionOptions WHERE QuestionId={q_video} AND IsCorrect=1;")
        form(owner, v_editor, v_editor, lesson_form(subject, v_title, status="Published"))
        moments = f"{v_editor}/contents/{content}/checkpoints"
        form(owner, moments, moments, [("time", "1:30"), ("questionId", q_video)])
        checkpoint = sql(f"SELECT Id FROM dbo.VideoCheckpoints WHERE LessonContentId={content};")
        v_page = f"/kids-lesson?id={v_lesson}"
        owner.request(v_page)
        form(owner, v_page, f"/kids-lesson/{v_lesson}/next")
        form(owner, v_page, f"/kids-lesson/{v_lesson}/answer", [("option", q_right)])
        answers = lambda: sql(f"SELECT CONCAT(COUNT(*), N'|', SUM(CASE WHEN VideoCheckpointId IS NULL THEN 1 ELSE 0 END)) FROM dbo.CheckpointAnswers WHERE ChildProfileId={kid};")
        check(answers() == "1|0", "the child answers the video question")
        form(owner, moments, f"{moments}/{checkpoint}/delete")
        check(sql(f"SELECT COUNT(*) FROM dbo.VideoCheckpoints WHERE Id={checkpoint};") == "0" and answers() == "1|1",
              "BUG-017 removing the question from the video keeps the child's answer")
        # Placed again earlier in the video: the child is already past that point and answered it, so it is not asked again.
        form(owner, moments, moments, [("time", "1:00"), ("questionId", q_video)])
        body = owner.request(v_page)[2]
        check(f"/kids-lesson/{v_lesson}/answer" not in body and answers() == "1|1", "a question placed again before the child's place is not asked a second time")
        # Two kept answers of one child fit the one-answer-per-question index (it skips kept rows).
        sql(f"INSERT dbo.CheckpointAnswers(ChildProfileId, VideoCheckpointId, QuestionId, IsCorrect, Skipped, Tries) VALUES ({kid}, NULL, {q_video}, 0, 1, 1);")
        check(answers() == "2|2", "BUG-017 several kept answers of one child fit the index")
        form(owner, v_editor, f"{v_editor}/contents", reading(2))  # a published lesson keeps at least one part
        form(owner, v_editor, f"{v_editor}/contents/{content}/delete")
        check(answers() == "2|2" and sql(f"SELECT COUNT(*) FROM dbo.LessonContents WHERE Id={content};") == "0", "BUG-017 removing the video keeps every answer")
        form(owner, v_editor, f"{v_editor}/questions/{q_video}/delete")
        check(sql(f"SELECT COUNT(*) FROM dbo.Questions WHERE Id={q_video};") == "1", "a question the child answered is not deleted")
        status, headers, body = owner.request(f"/privacy/{kid}/export", [("__RequestVerificationToken", smoke.token_from(owner.request("/privacy", raw=True)[2]))], raw=True)
        check(status == 200 and "Cau video" in body, "BUG-017 the child's data export still lists the kept answers with their question")

        # ---------- BUG-062: YouTube channel and website addresses ----------
        new_source = lambda address, name: form(admin, "/admin-sources/new", "/admin-sources/new", [("Url", address), ("Name", name), ("Description", "Nguon thu")])
        new_source(f"https://www.youtube.com/CHANNEL/{CHANNEL}/videos", f"Kenh hoa {TAG}")
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE ExternalId=N'{CHANNEL}';") == "1", "BUG-062 a channel address in capitals is accepted")
        new_source(f"https://www.youtube.com/channel/{CHANNEL}x", f"Kenh dai {TAG}")
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE ExternalId LIKE N'{CHANNEL}%';") == "1", "BUG-062 a channel id that is too long is refused, not cut short")
        new_source(f"{SITE}?id=1", f"Trang mot {TAG}")
        new_source(f"{SITE}?id=2", f"Trang hai {TAG}")
        check(sql(f"SELECT COUNT(*) FROM dbo.ContentSources WHERE Url LIKE N'{SITE}%';") == "2", "BUG-062 two pages of one site that differ by query are two sources")

        # ---------- BUG-048: a child is deleted together with its consent ----------
        spare = add_child(owner.client, "Be Du Phong")
        check(sql(f"SELECT COUNT(*) FROM dbo.UserConsents WHERE ChildProfileId={spare};") != "0", "the new child has a consent row")
        token = json.loads(re.search(r'window\.SL_CSRF = ("[^"]+")', owner.request("/profiles", raw=True)[2]).group(1))
        # Through Devices: a parent page goes without the child-mode cookie, as from the parent's phone.
        status = owner.request(f"/children/{spare}/delete", [("confirm", "1")], {"RequestVerificationToken": token})[0]
        check(status in (200, 204) and sql(f"SELECT COUNT(*) FROM dbo.ChildProfiles WHERE Id={spare};") == "0"
              and sql(f"SELECT COUNT(*) FROM dbo.UserConsents WHERE ChildProfileId={spare};") == "0", "BUG-048 deleting a child with a consent works (consent first)")
        check(sql(f"BEGIN TRY BEGIN TRANSACTION; DELETE FROM dbo.ChildProfiles WHERE Id={kid}; ROLLBACK; SELECT N'deleted'; END TRY "
                  "BEGIN CATCH IF @@TRANCOUNT > 0 ROLLBACK; SELECT N'refused'; END CATCH") == "refused",
              "BUG-048 SQL refuses to delete a child whose consent still points at it")

        # ---------- BUG-064: a password reset ends an old lockout (last: it signs the owner out everywhere) ----------
        sql(f"UPDATE dbo.Users SET LockoutEnd=DATEADD(hour, 1, SYSDATETIMEOFFSET()), AccessFailedCount=5 WHERE Email=N'{OWNER}';")
        locked = smoke.Client(url)
        check(locked.post_form("/login", {"Email": OWNER, "Password": PASSWORD})[0] != 302, "a locked account cannot sign in")
        before = len(list(directory.glob("*.eml")))
        locked.post_form("/recover", {"Email": OWNER})
        _, reset = smoke.mail_link(directory, OWNER, "/reset-password", after_count=before)
        new_password = PASSWORD + "x"
        reset_form = "/reset-password?" + urllib.parse.urlencode(reset)
        check(locked.post_form(reset_form, {"Email": OWNER, "Token": reset["token"], "Password": new_password, "ConfirmPassword": new_password})[0] == 302,
              "the owner resets the password from the e-mail")
        check(sql(f"SELECT CONCAT(CASE WHEN LockoutEnd IS NULL OR LockoutEnd < SYSDATETIMEOFFSET() THEN 0 ELSE 1 END, N'|', AccessFailedCount) FROM dbo.Users WHERE Email=N'{OWNER}';") == "0|0",
              "BUG-064 the reset clears the lockout")
        check(smoke.Client(url).post_form("/login", {"Email": OWNER, "Password": new_password})[0] == 302, "BUG-064 the owner signs in with the new password at once")


def main():
    try:
        with tempfile.TemporaryDirectory(prefix="safelearn-private-mail-") as temporary:
            checks(family.free_url(), Path(temporary))
    finally:
        emails = f"N'{OWNER}', N'{ADMIN}'"
        ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({emails})"
        lessons = f"SELECT Id FROM dbo.Lessons WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}')"
        quizzes = f"SELECT Id FROM dbo.Quizzes WHERE LessonId IN ({lessons})"
        children = f"SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids})"
        for statement in (
                f"DELETE FROM dbo.CheckpointAnswers WHERE ChildProfileId IN ({children});",
                f"DELETE FROM dbo.VideoCheckpoints WHERE LessonContentId IN (SELECT Id FROM dbo.LessonContents WHERE LessonId IN ({lessons}));",
                f"DELETE FROM dbo.QuizAttemptAnswers WHERE QuizId IN ({quizzes});", f"DELETE FROM dbo.QuizAttempts WHERE QuizId IN ({quizzes});",
                f"DELETE FROM dbo.Assignments WHERE QuizId IN ({quizzes}) OR LessonId IN ({lessons});", f"DELETE FROM dbo.QuizQuestions WHERE QuizId IN ({quizzes});",
                f"DELETE FROM dbo.Quizzes WHERE Id IN ({quizzes});",
                f"DELETE FROM dbo.QuestionOptions WHERE QuestionId IN (SELECT Id FROM dbo.Questions WHERE LessonId IN ({lessons}));",
                f"DELETE FROM dbo.Questions WHERE LessonId IN ({lessons});",
                *[f"DELETE FROM dbo.{table} WHERE LessonId IN ({lessons});" for table in ("ContentReports", "LessonActivities", "Favorites", "LessonContents")],
                f"DELETE FROM dbo.Lessons WHERE Id IN ({lessons});",
                f"DELETE FROM dbo.SourceVideos WHERE VideoId=N'{VIDEO}';",
                f"DELETE FROM dbo.ContentSources WHERE ExternalId LIKE N'{CHANNEL}%' OR Url LIKE N'{SITE}%';",
                f"DELETE FROM dbo.Notifications WHERE UserId IN ({ids});",
                *[f"DELETE FROM dbo.{table} WHERE ChildProfileId IN ({children});" for table in ("DailyUsages", "LearningSessions", "Streaks", "SubjectProgresses", "UserConsents")],
                f"DELETE FROM dbo.ChildProfiles WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.SubjectGrades WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}');", f"DELETE FROM dbo.Subjects WHERE Code=N'{CODE}';",
                f"DELETE FROM dbo.AuditLogs WHERE ActorId IN ({ids}) OR EntityId IN ({ids});", f"DELETE FROM dbo.LoginHistories WHERE UserNameTried IN ({emails});",
                f"DELETE FROM dbo.Users WHERE Email IN ({emails});"):
            sql(statement)
        check(sql(f"SELECT COUNT(*) FROM dbo.Users WHERE Email IN ({emails});") == "0" and sql(f"SELECT COUNT(*) FROM dbo.Subjects WHERE Code=N'{CODE}';") == "0",
              "generated batch 4 data is cleaned up")
    print(f"RESULT {smoke.checks}/{smoke.checks} passed (bug backlog batch 4)")


if __name__ == "__main__":
    main()
