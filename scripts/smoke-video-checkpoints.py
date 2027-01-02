"""Exercise hand-written questions placed in a lesson video (video checkpoints) on real SQL.

A parent places questions at moments of a family lesson's video; an admin does the same in a standard lesson.
The child sees the video cut at those moments, cannot skip a question, and opens the next stretch only with a right answer.
Uses the existing smoke harness, disposable UUID accounts and private email pickup. Build first. Removes everything it creates.
"""

import importlib.util
from pathlib import Path
import sys
import tempfile
import uuid


sys.dont_write_bytecode = True
family_spec = importlib.util.spec_from_file_location("family_smoke", Path(__file__).with_name("smoke-family.py"))
family = importlib.util.module_from_spec(family_spec)
family_spec.loader.exec_module(family)
smoke = family.smoke
check, sql = smoke.check, smoke.sql
form, register, add_child, lesson_form, question, lesson_id = family.form, family.register, family.add_child, family.lesson_form, family.question, family.lesson_id

RUN = uuid.uuid4().hex
AUTHOR = f"sql-smoke-vc-author-{RUN}@example.invalid"
OTHER = f"sql-smoke-vc-other-{RUN}@example.invalid"
ADMIN = f"sql-smoke-vc-admin-{RUN}@example.invalid"
family.PASSWORD = PASSWORD = f"VcTest1{RUN}"
CODE = f"VC{RUN[:8].upper()}"
family.KEY = KEY = CODE.lower()
TAG = RUN[:6]
VIDEO = f"v{RUN[1:11]}"


def checks(url, directory):
    with smoke.running_app(url, directory):
        check(sql("SELECT CASE WHEN OBJECT_ID(N'dbo.VideoCheckpoints') IS NOT NULL THEN 1 ELSE 0 END;") == "1", "the app creates the VideoCheckpoints table at startup")
        register(directory, url, AUTHOR, "Checkpoint author")
        register(directory, url, OTHER, "Checkpoint other")
        register(directory, url, ADMIN, "Checkpoint admin")
        admin_id = sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{ADMIN}';")
        sql(f"DELETE FROM dbo.UserRoles WHERE UserId=N'{admin_id}';")
        sql(f"INSERT dbo.UserRoles(UserId, RoleId) SELECT N'{admin_id}', Id FROM dbo.Roles WHERE NormalizedName=N'ADMIN';")
        sql(f"INSERT dbo.Subjects(Code, Name, IconKey, ColorKey, SortOrder, IsActive) VALUES (N'{CODE}', N'Mon video {TAG}', N'star', N'blue', 91, 1);")
        sql(f"INSERT dbo.SubjectGrades(SubjectId, GradeLevelId) SELECT s.Id, g.Id FROM dbo.Subjects s CROSS JOIN dbo.GradeLevels g WHERE s.Code=N'{CODE}' AND g.Level=2;")
        subject = sql(f"SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}';")
        # A 5-minute approved video.
        sql(f"INSERT dbo.SourceVideos(Platform, VideoId, Title, Status, DurationSec) VALUES (N'YouTube', N'{VIDEO}', N'Video moc {TAG}', N'Approved', 300);")
        video = sql(f"SELECT Id FROM dbo.SourceVideos WHERE VideoId=N'{VIDEO}';")

        author, other, admin = smoke.Client(url), smoke.Client(url), smoke.Client(url)
        for client, email in ((author, AUTHOR), (other, OTHER), (admin, ADMIN)):
            check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in")
        author_kid = add_child(author, "Be Xem Video")
        second_kid = add_child(author, "Be Xem Lai")
        author, other = smoke.Devices(author), smoke.Devices(other)

        # ---------- the parent places questions in a family lesson video ----------
        title = f"Bai video {TAG}"
        form(author, "/family-lessons/new", "/family-lessons/new", lesson_form(subject, title))
        lesson = lesson_id(title)
        editor = f"/family-lessons/{lesson}"
        form(author, editor, f"{editor}/contents", [("Kind", "Video"), ("VideoId", video)])
        content = sql(f"SELECT Id FROM dbo.LessonContents WHERE LessonId={lesson};")
        form(author, editor, editor, lesson_form(subject, title, status="Published"))
        page = f"{editor}/contents/{content}/checkpoints"
        check("Bài chưa có câu hỏi trắc nghiệm nào đã duyệt" in author.request(page)[2], "VC-03 without approved questions the page asks to write one first")
        form(author, editor, f"{editor}/questions", question("Cau mot", ["Dung", "Sai"], 0))
        form(author, editor, f"{editor}/questions", question("Cau hai", ["A", "B", "C"], 2))
        q1, q2 = (sql(f"SELECT Id FROM dbo.Questions WHERE LessonId={lesson} AND Text=N'{text}';") for text in ("Cau mot", "Cau hai"))
        right1, wrong1 = (sql(f"SELECT Id FROM dbo.QuestionOptions WHERE QuestionId={q1} AND IsCorrect={flag};") for flag in (1, 0))
        right2 = sql(f"SELECT Id FROM dbo.QuestionOptions WHERE QuestionId={q2} AND IsCorrect=1;")
        wrong2 = sql(f"SELECT TOP 1 Id FROM dbo.QuestionOptions WHERE QuestionId={q2} AND IsCorrect=0 ORDER BY Id;")

        status, _, body = author.request(page)
        check(status == 200 and "Cau mot" in body and VIDEO in body and "Câu hỏi giữa video" in author.request(editor)[2],
              "the editor links a video part to its checkpoint page, which offers the lesson's questions")
        check(other.request(page)[0] == 404, "another parent cannot open the checkpoint page")
        count = lambda: sql(f"SELECT COUNT(*) FROM dbo.VideoCheckpoints WHERE LessonContentId={content};")
        form(author, page, page, [("time", "abc"), ("questionId", q1)])
        form(author, page, page, [("time", "6:00"), ("questionId", q1)])
        check(count() == "0", "a time that is not m:ss or falls after the end of the video is refused")
        form(author, page, page, [("time", "1:30"), ("questionId", q1)])
        check(sql(f"SELECT CAST(AtSec AS nvarchar) + N'|' + CAST(QuestionId AS nvarchar) FROM dbo.VideoCheckpoints WHERE LessonContentId={content};") == f"90|{q1}",
              "the parent places question 1 at 1:30")
        form(author, page, page, [("time", "2:30"), ("questionId", q1)])
        form(author, page, page, [("time", "1:35"), ("questionId", q2)])
        check(count() == "1", "the same question twice, or two questions 5 seconds apart, are refused")
        form(other, page, page, [("time", "3:00"), ("questionId", q2)])
        check(count() == "1", "another parent cannot place questions in this video")
        form(author, page, page, [("time", "3:00"), ("questionId", q2)])
        check(count() == "2", "the parent places question 2 at 3:00")

        # ---------- the child learns: video 0–1:30, question 1, video 1:30–3:00, question 2, video 3:00–end ----------
        form(author, "/kids-picker", f"/kids-picker/{author_kid}")
        lesson_page = f"/kids-lesson?id={lesson}"
        body = author.request(lesson_page)[2]
        check('data-end="90"' in body and "start=90" not in body and "Cau mot" not in body,
              "the child sees the first stretch (0–1:30) only; the question and the rest stay locked")
        progress = lambda: sql(f"SELECT ProgressPercent FROM dbo.LessonActivities WHERE LessonId={lesson} AND ChildProfileId={author_kid};")
        form(author, lesson_page, f"/kids-lesson/{lesson}/next")
        check(progress() == "20" and "Cau mot" in author.request(lesson_page)[2], "after the first stretch (1 of 5 parts) question 1 shows")
        form(author, lesson_page, f"/kids-lesson/{lesson}/next")
        check(progress() == "20", "the child cannot skip the question with 'next'")
        form(author, lesson_page, f"/kids-lesson/{lesson}/answer")
        check(progress() == "20" and "Con chọn một đáp án" in author.request(lesson_page)[2], "VC-20 answering without an option asks to choose one")
        form(author, lesson_page, f"/kids-lesson/{lesson}/answer", [("option", right2)])
        check(progress() == "20", "an option of another question is not accepted")
        form(author, lesson_page, f"/kids-lesson/{lesson}/answer", [("option", wrong1)])
        body = author.request(lesson_page)[2]
        check(progress() == "20" and "Chưa đúng rồi" in body and "Đáp án đúng: Dung" in body.replace("<b>", "").replace("</b>", "")
              and "Giai thich" in body and "Bỏ qua, xem tiếp video" in body and "Thử lại" in body,
              "a wrong answer shows the right answer and the explanation, with 'try again' and 'skip'")
        form(author, lesson_page, f"/kids-lesson/{lesson}/answer", [("option", right1)])
        check(progress() == "40" and all(part in author.request(lesson_page)[2] for part in ("start=90", 'data-end="180"')), "the right answer opens the next stretch (1:30–3:00)")
        form(author, lesson_page, f"/kids-lesson/{lesson}/next")
        check(progress() == "60" and "Cau hai" in author.request(lesson_page)[2], "after the second stretch question 2 shows")
        form(author, lesson_page, f"/kids-lesson/{lesson}/skip")
        form(author, lesson_page, f"/kids-lesson/{lesson}/skip", [("option", right2)])
        form(author, lesson_page, f"/kids-lesson/{lesson}/skip", [("option", wrong1)])
        check(progress() == "60", "skipping needs a wrong answer to this question (no answer, the right one or another question's do not count)")
        form(author, lesson_page, f"/kids-lesson/{lesson}/answer", [("option", wrong2)])
        form(author, lesson_page, f"/kids-lesson/{lesson}/skip", [("option", wrong2)])
        check(progress() == "80", "after a wrong answer and its explanation the child skips to the last stretch")
        form(author, lesson_page, f"/kids-lesson/{lesson}/next")
        check(progress() == "100", "watching the last stretch finishes all 5 parts")

        # ---------- answers are kept, and a question done once is never asked again ----------
        answer_row = lambda kid, q: sql("SELECT CAST(Tries AS nvarchar) + N'|' + CAST(IsCorrect AS nvarchar) + N'|' + CAST(Skipped AS nvarchar) "
                                        f"FROM dbo.CheckpointAnswers WHERE ChildProfileId={kid} AND QuestionId={q};")
        check(answer_row(author_kid, q1) == "2|1|0" and answer_row(author_kid, q2) == "1|0|1",
              "VC-31 each answer is stored: question 1 right on the 2nd try, question 2 skipped after 1 wrong try")
        form(author, lesson_page, f"/kids-lesson/{lesson}/complete")
        body = author.request(lesson_page)[2]
        check(sql(f"SELECT Status FROM dbo.LessonActivities WHERE LessonId={lesson} AND ChildProfileId={author_kid};") == "Completed"
              and 'data-end=""' in body and "start=90" not in body and f"/kids-lesson/{lesson}/answer" not in body,
              "VC-32 a finished lesson opened again plays the video whole, with no question to answer")
        check("Con đã làm 2 câu hỏi trong video này" in body and "Cau mot" in body and "Cau hai" in body and "con đã bỏ qua câu này" in body,
              "VC-33 the video shows a recap of its questions with the child's answers")
        form(author, lesson_page, f"/kids-lesson/{lesson}/answer", [("option", wrong1)])
        check(answer_row(author_kid, q1) == "2|1|0", "VC-34 posting an answer again to a finished lesson changes nothing")

        # VC-35: the parts move (a question taken out after the child passed question 1): question 1 is not asked again.
        form(author, "/kids-picker", f"/kids-picker/{second_kid}")
        second = lambda: sql(f"SELECT ProgressPercent FROM dbo.LessonActivities WHERE LessonId={lesson} AND ChildProfileId={second_kid};")
        form(author, lesson_page, f"/kids-lesson/{lesson}/next")
        form(author, lesson_page, f"/kids-lesson/{lesson}/answer", [("option", right1)])
        check(second() == "40" and answer_row(second_kid, q1) == "1|1|0", "the second child answers question 1 right on the first try")
        moved = sql(f"SELECT Id FROM dbo.VideoCheckpoints WHERE LessonContentId={content} AND QuestionId={q2};")
        sql(f"DELETE FROM dbo.VideoCheckpoints WHERE Id={moved};")
        body = author.request(lesson_page)[2]
        check(second() == "67" and f"/kids-lesson/{lesson}/answer" not in body and "start=90" in body,
              "VC-35 with 3 parts now, the old progress points at question 1 again, but it is skipped because it was answered")
        sql(f"INSERT dbo.VideoCheckpoints(LessonContentId, AtSec, QuestionId) VALUES ({content}, 180, {q2});")

        # ---------- removing ----------
        checkpoint = sql(f"SELECT Id FROM dbo.VideoCheckpoints WHERE LessonContentId={content} AND QuestionId={q1};")
        form(author, page, f"{page}/{checkpoint}/delete")
        check(count() == "1" and sql(f"SELECT COUNT(*) FROM dbo.Questions WHERE Id={q1};") == "1", "removing a checkpoint keeps the question")
        form(author, editor, f"{editor}/questions/{q2}/delete")
        # The child already answered (skipped) q2: it is archived, not deleted, so the answer stays in the child's history (BUG-017).
        check(sql(f"SELECT Status FROM dbo.Questions WHERE Id={q2};") == "Archived" and count() == "0", "VC-12 the parent removes a placed question and its checkpoint goes too")
        check(sql(f"SELECT COUNT(*) FROM dbo.CheckpointAnswers WHERE QuestionId={q2} AND VideoCheckpointId IS NULL;") != "0",
              "VC-12 the child's answer to the removed question is kept")

        # ---------- an admin does the same in a standard lesson ----------
        sql("INSERT dbo.Lessons(SubjectId, GradeLevelId, Title, LessonType, DurationMin, SortOrder, Status, CreatedById, CreatedAt, UpdatedAt) "
            f"SELECT {subject}, g.Id, N'Bai chuan video {TAG}', N'Video', 5, 1, N'Draft', N'{admin_id}', SYSUTCDATETIME(), SYSUTCDATETIME() FROM dbo.GradeLevels g WHERE g.Level=2;")
        standard = lesson_id(f"Bai chuan video {TAG}")
        sql(f"INSERT dbo.LessonContents(LessonId, ContentKind, SourceVideoId, SortOrder) VALUES ({standard}, N'Video', {video}, 1);")
        standard_content = sql(f"SELECT Id FROM dbo.LessonContents WHERE LessonId={standard};")
        sql("INSERT dbo.Questions(LessonId, Text, QuestionType, Difficulty, Origin, Status, CreatedById, CreatedAt) "
            f"VALUES ({standard}, N'Cau chuan', N'TrueFalse', 1, N'Manual', N'Published', N'{admin_id}', SYSUTCDATETIME());")
        standard_q = sql(f"SELECT Id FROM dbo.Questions WHERE LessonId={standard};")
        sql(f"INSERT dbo.QuestionOptions(QuestionId, Text, IsCorrect, SortOrder) VALUES ({standard_q}, N'Dung', 1, 1), ({standard_q}, N'Sai', 0, 2);")
        admin_page = f"/admin-lesson/{standard}/contents/{standard_content}/checkpoints"
        check(admin.request(admin_page)[0] == 200 and "Câu hỏi giữa video" in admin.request(f"/admin-lesson/{standard}")[2], "the admin opens the checkpoint page of a standard lesson")
        check(author.request(admin_page)[0] != 200, "a parent cannot open the admin checkpoint page")
        form(admin, admin_page, admin_page, [("time", "0:45"), ("questionId", standard_q)])
        check(sql(f"SELECT AtSec FROM dbo.VideoCheckpoints WHERE LessonContentId={standard_content};") == "45", "VC-30 the admin places a question at 0:45")
        check(sql(f"SELECT COUNT(*) FROM dbo.AuditLogs WHERE ActorId=N'{admin_id}' AND Action LIKE N'%AddVideoCheckpoint%';") != "0", "VC-30 the admin's change is in the activity log")

        # VC-09: at most 8 questions in one video.
        for number in range(2, 10):
            sql("INSERT dbo.Questions(LessonId, Text, QuestionType, Difficulty, Origin, Status, CreatedById, CreatedAt) "
                f"VALUES ({standard}, N'Cau chuan {number}', N'TrueFalse', 1, N'Manual', N'Published', N'{admin_id}', SYSUTCDATETIME());")
            extra = sql(f"SELECT Id FROM dbo.Questions WHERE LessonId={standard} AND Text=N'Cau chuan {number}';")
            sql(f"INSERT dbo.QuestionOptions(QuestionId, Text, IsCorrect, SortOrder) VALUES ({extra}, N'Dung', 1, 1), ({extra}, N'Sai', 0, 2);")
            form(admin, admin_page, admin_page, [("time", str(60 + number * 20)), ("questionId", extra)])
        standard_count = lambda: sql(f"SELECT COUNT(*) FROM dbo.VideoCheckpoints WHERE LessonContentId={standard_content};")
        check(standard_count() == "8" and "tối đa 8 câu" in admin.request(admin_page)[2], "VC-09 a video takes at most 8 questions")

        # VC-13: removing the video part removes its checkpoints.
        form(admin, f"/admin-lesson/{standard}", f"/admin-lesson/{standard}/contents/{standard_content}/delete")
        check(sql(f"SELECT COUNT(*) FROM dbo.LessonContents WHERE Id={standard_content};") == "0" and standard_count() == "0",
              "VC-13 deleting the video part deletes its checkpoints")


def main():
    try:
        with tempfile.TemporaryDirectory(prefix="safelearn-private-mail-") as temporary:
            checks(family.free_url(), Path(temporary))
    finally:
        emails = f"N'{AUTHOR}', N'{OTHER}', N'{ADMIN}'"
        ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({emails})"
        lessons = f"SELECT Id FROM dbo.Lessons WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}')"
        quizzes = f"SELECT Id FROM dbo.Quizzes WHERE LessonId IN ({lessons})"
        for statement in (
                f"DELETE FROM dbo.CheckpointAnswers WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids}));",
                f"DELETE FROM dbo.VideoCheckpoints WHERE LessonContentId IN (SELECT Id FROM dbo.LessonContents WHERE LessonId IN ({lessons}));",
                f"DELETE FROM dbo.QuizAttemptAnswers WHERE QuizId IN ({quizzes});", f"DELETE FROM dbo.QuizAttempts WHERE QuizId IN ({quizzes});",
                f"DELETE FROM dbo.Assignments WHERE QuizId IN ({quizzes}) OR LessonId IN ({lessons});", f"DELETE FROM dbo.QuizQuestions WHERE QuizId IN ({quizzes});",
                f"DELETE FROM dbo.Quizzes WHERE Id IN ({quizzes});",
                f"DELETE FROM dbo.QuestionOptions WHERE QuestionId IN (SELECT Id FROM dbo.Questions WHERE LessonId IN ({lessons}));",
                f"DELETE FROM dbo.Questions WHERE LessonId IN ({lessons});",
                *[f"DELETE FROM dbo.{table} WHERE LessonId IN ({lessons});" for table in ("ContentReports", "LessonActivities", "Favorites", "LessonContents")],
                f"DELETE FROM dbo.Lessons WHERE Id IN ({lessons});",
                f"DELETE FROM dbo.SourceVideos WHERE VideoId=N'{VIDEO}';",
                f"DELETE FROM dbo.Notifications WHERE UserId IN ({ids});",
                *[f"DELETE FROM dbo.{table} WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids}));"
                  for table in ("DailyUsages", "LearningSessions", "Streaks", "SubjectProgresses")],
                f"DELETE FROM dbo.UserConsents WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids})); DELETE FROM dbo.ChildProfiles WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.SubjectGrades WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}');", f"DELETE FROM dbo.Subjects WHERE Code=N'{CODE}';",
                f"DELETE FROM dbo.AuditLogs WHERE ActorId IN ({ids}) OR EntityId IN ({ids});", f"DELETE FROM dbo.LoginHistories WHERE UserNameTried IN ({emails});",
                f"DELETE FROM dbo.Users WHERE Email IN ({emails});"):
            sql(statement)
        check(sql(f"SELECT COUNT(*) FROM dbo.Users WHERE Email IN ({emails});") == "0" and sql(f"SELECT COUNT(*) FROM dbo.Subjects WHERE Code=N'{CODE}';") == "0",
              "generated checkpoint data is cleaned up")
    print(f"RESULT {smoke.checks}/{smoke.checks} passed (video checkpoints)")


if __name__ == "__main__":
    main()
