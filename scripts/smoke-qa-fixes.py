"""Regression checks for the QA report on commit 7d96869 (FIX-01..20, NEW-01..06) on real SQL.

Uses the existing smoke harness, disposable UUID accounts and private email pickup. Build first.
Removes only the subjects, lessons, files, children and accounts it creates.
"""

from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
import importlib.util
import json
from pathlib import Path
import re
import socket
import sys
import tempfile
import urllib.error
import urllib.parse
import urllib.request
import uuid


sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("auth_smoke", Path(__file__).with_name("smoke-sql-auth.py"))
smoke = importlib.util.module_from_spec(spec)
spec.loader.exec_module(smoke)
check, sql = smoke.check, smoke.sql

RUN = uuid.uuid4().hex
TAG = RUN[:6]
PARENT, OTHER, ADMIN, SECOND = (f"sql-smoke-qa-{name}-{RUN}@example.invalid" for name in ("parent", "other", "admin", "second"))
EMAILS = (PARENT, OTHER, ADMIN, SECOND)
PASSWORD = f"QaTest1{RUN}"
CODES = (f"QA{RUN[:8].upper()}", f"QB{RUN[:8].upper()}")
PNG = bytes.fromhex("89504E470D0A1A0A0000000D4948445200000001000000010802000000907753DE0000000C49444154789C63F8CFC0000003010100C9FE92EF0000000049454E44AE426082")
files = []
REPORT = "7d96869"


def free_url():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return f"http://127.0.0.1:{listener.getsockname()[1]}"


def register(directory, url, email, name):
    client = smoke.Client(url)
    status, _, _ = client.post_form("/register", {"FullName": name, "Email": email, "Password": PASSWORD, "ConfirmPassword": PASSWORD, "Agree": "true"})
    check(status == 302 and smoke.confirm(client, smoke.mail_link(directory, email, "/confirm-email"))[0] == 302, f"registers {name}")


def sign_in(url, email):
    client = smoke.Client(url)
    check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in")
    return client


def token(client, page):
    body = client.request(page, raw=True)[2]
    return smoke.token_from(body) if 'name="__RequestVerificationToken"' in body else json.loads(re.search(r'window\.SL_CSRF = ("[^"]+")', body).group(1))


def form(client, page, path, pairs=()):
    return client.request(path, list(pairs) + [("__RequestVerificationToken", token(client, page))])


def send_json(client, path, values):
    request = urllib.request.Request(client.url + path, data=json.dumps(values).encode(),
                                     headers={"Content-Type": "application/json", "RequestVerificationToken": token(client, "/profiles")})
    with client.opener.open(request, timeout=10) as response:
        return json.loads(response.read())


def upload(client, page, path, name, content, values=()):
    boundary = uuid.uuid4().hex
    fields = [("__RequestVerificationToken", token(client, page)), *values]
    body = "".join(f'--{boundary}\r\nContent-Disposition: form-data; name="{key}"\r\n\r\n{value}\r\n' for key, value in fields).encode()
    body += (f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="{name}"\r\nContent-Type: application/octet-stream\r\n\r\n').encode()
    body += content + f"\r\n--{boundary}--\r\n".encode()
    request = urllib.request.Request(client.url + path, data=body, headers={"Content-Type": f"multipart/form-data; boundary={boundary}"})
    try:
        with client.opener.open(request, timeout=10) as response:
            return response.code
    except urllib.error.HTTPError as error:
        return error.code


def status_of(client, path):
    """Status only: the body of a stored file is not text."""
    try:
        with client.opener.open(client.url + path, timeout=10) as response:
            return response.code
    except urllib.error.HTTPError as error:
        return error.code


def add_lesson(subject, title, admin_id, owner=None, grade=2):
    sql("INSERT dbo.Lessons(SubjectId, GradeLevelId, Title, LessonType, DurationMin, SortOrder, Status, CreatedById, CreatedAt, UpdatedAt, PublishedAt, OwnerParentId) "
        f"SELECT {subject}, g.Id, N'{title}', N'Reading', 5, 1, N'{'Draft' if owner else 'Published'}', N'{owner or admin_id}', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME(), "
        f"{f'N{chr(39)}{owner}{chr(39)}' if owner else 'NULL'} FROM dbo.GradeLevels g WHERE g.Level={grade};")
    lesson = sql(f"SELECT Id FROM dbo.Lessons WHERE Title=N'{title}';")
    sql(f"INSERT dbo.LessonContents(LessonId, ContentKind, Title, Body, SortOrder) VALUES ({lesson}, N'Reading', N'Doc', N'Noi dung', 1);")
    return lesson


def user_id(email):
    return sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{email}';")


def admin_checks(url, admin, second, parent, other):
    admin_id, second_id, parent_id = user_id(ADMIN), user_id(SECOND), user_id(PARENT)

    # FIX-01 and FIX-06: an empty or unreadable form is answered, never a server error
    edit = f"/admin-users/{parent_id}/edit"
    for page, path, fields in (
            ("/admin-users/new", "/admin-users/new", ("FullName", "Email", "Role")), (edit, edit, ("FullName", "Email")),
            ("/admin-catalog/subjects/new", "/admin-catalog/subjects/new", ("Code", "Name", "ColorKey", "IconKey")),
            ("/admin-lesson/new", "/admin-lesson/new", ("Title", "Summary"))):
        check(form(admin, page, path, [(field, "") for field in fields])[0] == 200, f"an empty form at {path.replace(parent_id, '{id}')} comes back with messages")
        check(form(admin, page, path)[0] in (200, 400), f"missing fields at {path.replace(parent_id, '{id}')} are no server error")
    crowd = [(f"x{i}", "1") for i in range(1100)]
    check(admin.request("/admin-users/new", crowd, headers={"RequestVerificationToken": token(admin, "/admin-users/new")})[0] == 400, "a form with too many fields answers 400")

    # FIX-07: a field called Code does not replace the error code
    status, _, body = form(admin, "/admin-catalog/subjects/new", "/admin-catalog/subjects/99999999/edit", [("Code", "500"), ("Name", "x"), ("ColorKey", "blue")])
    check(status == 404 and "500" not in re.sub(r"<[^>]+>", " ", body[body.find("<body"):]), "a form field named Code keeps the 404 page a 404 page")

    # FIX-09: a profile photo is for its owner and the admins
    check(upload(parent, "/settings", "/settings/avatar", "a.png", PNG) == 302, "the parent uploads a photo")
    avatar = sql(f"SELECT AvatarUrl FROM dbo.Users WHERE Id=N'{parent_id}';")
    files.append(avatar)
    check([status_of(client, avatar) for client in (parent, admin, other, smoke.Client(url))] == [200, 200, 404, 404], "only the owner and admins open the photo")

    # FIX-13: a picture cut short is refused
    stored = lambda: sql(f"SELECT AvatarUrl FROM dbo.Users WHERE Id=N'{parent_id}';")
    upload(parent, "/settings", "/settings/avatar", "b.png", PNG[:-20])
    upload(parent, "/settings", "/settings/avatar", "c.png", PNG[:41] + b"\x00" * 12 + PNG[53:])
    check(stored() == avatar and status_of(parent, avatar) == 200, "a broken PNG is refused and the old photo stays")

    # FIX-19: the accounts CSV shows family time
    sql(f"UPDATE dbo.Users SET CreatedAt='2026-03-01T20:00:00' WHERE Id=N'{parent_id}';")
    row = next(line for line in admin.request("/admin-users/export")[2].splitlines() if PARENT in line)
    check("2026-03-02" in row, "20:00 UTC is exported as the next day in Vietnam")

    # FIX-17: labels instead of codes
    check("Phụ huynh" in admin.request(f"/admin-users/{parent_id}")[2], "the account page shows Vietnamese role names")

    # FIX-05: two admins removing each other at the same moment
    for action, pairs in (("lock", []), ("role", [("role", "Parent")]), ("lock", []), ("role", [("role", "Parent")])):
        sessions = [(sign_in(url, ADMIN), second_id), (sign_in(url, SECOND), admin_id)]
        ready = [(client, target, token(client, f"/admin-users/{target}")) for client, target in sessions]
        with ThreadPoolExecutor(2) as pool:
            answers = list(pool.map(lambda item: item[0].request(f"/admin-users/{item[1]}/{action}", pairs + [("__RequestVerificationToken", item[2])])[0], ready))
        active = sql("SELECT COUNT(*) FROM dbo.Users u JOIN dbo.UserRoles l ON l.UserId=u.Id JOIN dbo.Roles r ON r.Id=l.RoleId "
                     f"WHERE r.NormalizedName=N'ADMIN' AND u.IsActive=1 AND u.Id IN (N'{admin_id}', N'{second_id}');")
        check(active == "1" and max(answers) < 500, f"two admins using '{action}' on each other leave exactly one ({active} left, answers {answers})")
        sql(f"UPDATE dbo.Users SET IsActive=1 WHERE Id IN (N'{admin_id}', N'{second_id}'); DELETE FROM dbo.UserRoles WHERE UserId IN (N'{admin_id}', N'{second_id}'); "
            f"INSERT dbo.UserRoles(UserId, RoleId) SELECT u.Id, r.Id FROM dbo.Users u CROSS JOIN dbo.Roles r WHERE u.Id IN (N'{admin_id}', N'{second_id}') AND r.NormalizedName=N'ADMIN';")


def child_checks(parent, subjects, lesson, other_lesson, draft):
    parent_id = user_id(PARENT)
    first, second = (send_json(parent, "/children", {"name": name, "cls": 2, "subjects": [CODES[0].lower(), CODES[1].lower()], "consent": True})["id"] for name in ("Be Mot", "Be Hai"))
    family = smoke.Devices(parent)

    # FIX-03: a family's own draft file is closed in child mode, open to the parent
    check(upload(parent, f"/family-lessons/{draft}", f"/family-lessons/{draft}/contents", "anh.png", PNG, [("Kind", "Image"), ("Title", "Anh")]) == 302, "the parent adds a picture to a draft")
    picture = sql(f"SELECT FileUrl FROM dbo.LessonContents WHERE LessonId={draft} AND FileUrl IS NOT NULL;")
    files.append(picture)
    check(status_of(parent, picture) == 200, "the parent opens the draft's picture")
    child = smoke.clone(parent)
    check(form(child, "/kids-picker", f"/kids-picker/{first}")[0] == 302 and status_of(child, picture) == 404, "the draft's picture stays closed in child mode")
    check(status_of(child, sql(f"SELECT AvatarUrl FROM dbo.Users WHERE Id=N'{parent_id}';")) in (200, 404), "the parent's photo is answered in child mode")

    # FIX-15: a page left open from before the switch changes nothing for the other child
    page = f"/kids-lesson?id={lesson}"
    check(f"kid={first}" in child.request(page)[2], "the lesson page names its child")
    old = token(child, page)
    check(form(child, "/kids-picker", f"/kids-picker/{second}")[0] == 302, "the tablet switches to the other child")
    late = lambda path, pairs=(): child.request(f"{path}?kid={first}", list(pairs) + [("__RequestVerificationToken", old)])
    check(late(f"/kids-lesson/{lesson}/heartbeat", [("seconds", "30")])[0] == 409, "a heartbeat from the old page is refused")
    status, headers, _ = late(f"/kids-lesson/{lesson}/next")
    check(status == 302 and "/kids-home" in headers.get("Location", ""), "a button on the old page goes home")
    check("chưa lưu gì" in child.request("/kids-home")[2], "the child is told why")
    check(sql(f"SELECT COUNT(*) FROM dbo.DailyUsages WHERE ChildProfileId={second};") == "0"
          and sql(f"SELECT COUNT(*) FROM dbo.LessonActivities WHERE ChildProfileId={second} AND Status=N'Completed';") == "0", "nothing was saved for the other child")
    check(child.request(f"/kids-lesson/{lesson}/heartbeat?kid={second}", [("seconds", "2"), ("__RequestVerificationToken", old)])[0] == 200, "the current child's own page still works")

    # FIX-04: the limit is never passed and the slack is given once
    beat = lambda: child.request(f"/kids-lesson/{lesson}/heartbeat?kid={first}", [("seconds", "60"), ("__RequestVerificationToken", token(child, page))])[0]
    form(child, "/kids-picker", f"/kids-picker/{first}")
    used = lambda: int(sql(f"SELECT ISNULL(SUM(Seconds), 0) FROM dbo.DailyUsages WHERE ChildProfileId={first};"))
    beat()
    check(used() == 60, f"the first report counts in full ({used()})")
    started = datetime.now()
    for _ in range(6):
        beat()
    allowed = (datetime.now() - started).total_seconds() + 3
    check(used() - 60 <= allowed, f"six quick reports add no more than the time that passed ({used() - 60}s in {allowed:.1f}s)")
    sql(f"UPDATE dbo.DailyUsages SET Seconds=1790 WHERE ChildProfileId={first}; UPDATE dbo.TimeLimitPolicies SET DailyMinutes=30 WHERE ChildProfileId={first};")
    sql(f"IF NOT EXISTS (SELECT 1 FROM dbo.TimeLimitPolicies WHERE ChildProfileId={first}) INSERT dbo.TimeLimitPolicies(ChildProfileId, DailyMinutes, UpdatedById, UpdatedAt) VALUES ({first}, 30, N'{parent_id}', SYSUTCDATETIME());")
    sql(f"UPDATE dbo.LearningSessions SET StartedAt=DATEADD(second, -90, StartedAt), LastHeartbeatAt=DATEADD(second, -90, LastHeartbeatAt) WHERE ChildProfileId={first};")
    before = token(child, page)
    child.request(f"/kids-lesson/{lesson}/heartbeat", [("seconds", "60"), ("__RequestVerificationToken", before)])
    check(used() == 1800, f"a report near the limit stops at the limit ({used()})")
    sql(f"UPDATE dbo.LearningSessions SET LastHeartbeatAt=DATEADD(second, -90, LastHeartbeatAt), StartedAt=DATEADD(second, -90, StartedAt) WHERE ChildProfileId={first};")
    child.request(f"/kids-lesson/{lesson}/heartbeat", [("seconds", "60"), ("__RequestVerificationToken", before)])
    check(used() == 1800, "a late report after the limit adds nothing")

    # NEW-02: the attempt is scored by the questions, points and pass mark it started with
    sql(f"INSERT dbo.Quizzes(LessonId, Title, PassPercent, ShuffleQuestions, Status, CreatedAt) VALUES ({lesson}, N'Quiz {TAG}', 50, 0, N'Published', SYSUTCDATETIME());")
    quiz = sql(f"SELECT Id FROM dbo.Quizzes WHERE LessonId={lesson};")
    questions = []
    for number in (1, 2):
        sql(f"INSERT dbo.Questions(LessonId, Text, QuestionType, Difficulty, Origin, Status, CreatedById, CreatedAt) VALUES ({lesson}, N'Cau {number} {TAG}', N'SingleChoice', 1, N'Manual', N'Published', N'{user_id(ADMIN)}', SYSUTCDATETIME());")
        question = sql(f"SELECT Id FROM dbo.Questions WHERE Text=N'Cau {number} {TAG}';")
        sql(f"INSERT dbo.QuestionOptions(QuestionId, Text, IsCorrect, SortOrder) VALUES ({question}, N'dung', 1, 1), ({question}, N'sai', 0, 2);")
        sql(f"INSERT dbo.QuizQuestions(QuizId, QuestionId, SortOrder, Points) VALUES ({quiz}, {question}, {number}, 1);")
        questions.append(question)
    right = sql(f"SELECT Id FROM dbo.QuestionOptions WHERE QuestionId={questions[0]} AND IsCorrect=1;")
    form(child, "/kids-picker", f"/kids-picker/{second}")
    check(child.request(f"/kids-quiz?id={quiz}")[0] == 200, "the child starts the quiz")
    attempt = sql(f"SELECT Id FROM dbo.QuizAttempts WHERE QuizId={quiz} AND ChildProfileId={second};")
    check(sql(f"SELECT CAST(PassPercentAtStart AS varchar) + N'|' + QuestionPoints FROM dbo.QuizAttempts WHERE Id={attempt};") == "50|1,1", "the pass mark and points are fixed at the start")
    sql(f"UPDATE dbo.Questions SET Status=N'Archived' WHERE Id={questions[0]}; UPDATE dbo.QuizQuestions SET Points=9 WHERE QuizId={quiz} AND QuestionId={questions[1]}; UPDATE dbo.Quizzes SET PassPercent=90 WHERE Id={quiz};")
    form(child, "/kids-home", f"/kids-quiz/{attempt}/submit", [(f"q{questions[0]}", right)])
    scored = sql(f"SELECT CONCAT(CorrectCount, '|', TotalCount, '|', CAST(ScorePercent AS int), '|', Passed) FROM dbo.QuizAttempts WHERE Id={attempt};")
    check(scored == "1|2|50|1", f"changes made during the attempt do not change its score ({scored})")
    check(child.request(f"/kids-result?id={attempt}")[0] == 200, "the result page opens")

    # NEW-03: 1 second and 59 seconds are two days of learning
    monday = (datetime.now() - timedelta(days=datetime.now().weekday() + 7)).date()
    sql(f"INSERT dbo.DailyUsages(ChildProfileId, UsageDate, Seconds) VALUES ({second}, '{monday}', 1), ({second}, '{monday + timedelta(days=1)}', 59);")
    body = family.request(f"/weekly?child={second}&week={monday}")[2]
    check("1 phút trong 2 ngày" in body and "<1" in body, "the weekly report counts both short days")

    # NEW-04: history by subject and period, also in the CSV
    # The quiz list names its lesson too, so that attempt goes first.
    sql(f"DELETE FROM dbo.QuizAttemptAnswers WHERE AttemptId={attempt}; DELETE FROM dbo.QuizAttempts WHERE Id={attempt}; DELETE FROM dbo.LessonActivities WHERE ChildProfileId={second};")
    for item, when in ((lesson, "2026-03-01T20:00:00"), (other_lesson, "2026-03-05T05:00:00")):
        sql(f"INSERT dbo.LessonActivities(ChildProfileId, LessonId, Status, ProgressPercent, LastPositionSec, WatchSeconds, StartedAt, UpdatedAt) VALUES ({second}, {item}, N'Started', 10, 0, 60, '{when}', '{when}');")
    one, two = f"Bai A {TAG}", f"Bai B {TAG}"
    def shown(query):
        page_rows = family.request(f"/history?child={second}{query}")[2]
        csv_rows = family.request(f"/history/export?child={second}{query}")[2]
        check((one in page_rows, two in page_rows) == (one in csv_rows, two in csv_rows), f"page and CSV agree for '{query}'")
        return one in page_rows, two in page_rows
    check(shown("") == (True, True), "no filter lists both lessons")
    check(shown(f"&subject={subjects[0]}") == (True, False), "one subject")
    check(shown("&from=2026-03-02&to=2026-03-02") == (True, False), "one day, in Vietnam's calendar")
    check(shown("&from=2026-03-03") == (False, True) and shown(f"&subject={subjects[0]}&from=2026-03-03") == (False, False), "from a day, alone and with a subject")

    # NEW-01: an assignment left outside the new subjects is pointed out
    sql(f"INSERT dbo.Assignments(ChildProfileId, LessonId, AssignedById, Status, AssignedAt) VALUES ({second}, {other_lesson}, N'{parent_id}', N'Assigned', SYSUTCDATETIME());")
    answer = send_json(parent, f"/children/{second}", {"name": "Be Hai", "cls": 2, "subjects": [CODES[0].lower()], "consent": True})
    check("1 bài" in (answer.get("notice") or ""), "the parent is told about the assigned lesson outside the chosen subjects")
    answer = send_json(parent, f"/children/{second}", {"name": "Be Hai", "cls": 2, "subjects": [code.lower() for code in CODES], "consent": True})
    check(not answer.get("notice"), "no notice when nothing is outside")


def checks(url, directory):
    with smoke.running_app(url, directory):
        for email, name in ((PARENT, "Qa parent"), (OTHER, "Qa other"), (ADMIN, "Qa admin"), (SECOND, "Qa second")):
            register(directory, url, email, name)
        for email in (ADMIN, SECOND):
            sql(f"DELETE FROM dbo.UserRoles WHERE UserId=N'{user_id(email)}'; INSERT dbo.UserRoles(UserId, RoleId) SELECT N'{user_id(email)}', Id FROM dbo.Roles WHERE NormalizedName=N'ADMIN';")
        subjects = []
        for code in CODES:
            sql(f"INSERT dbo.Subjects(Code, Name, IconKey, ColorKey, SortOrder, IsActive) VALUES (N'{code}', N'Mon {code}', N'star', N'blue', 97, 1);")
            sql(f"INSERT dbo.SubjectGrades(SubjectId, GradeLevelId) SELECT s.Id, g.Id FROM dbo.Subjects s CROSS JOIN dbo.GradeLevels g WHERE s.Code=N'{code}' AND g.Level=2;")
            subjects.append(sql(f"SELECT Id FROM dbo.Subjects WHERE Code=N'{code}';"))
        lesson, other_lesson = (add_lesson(subject, f"Bai {letter} {TAG}", user_id(ADMIN)) for subject, letter in zip(subjects, "AB"))
        draft = add_lesson(subjects[0], f"Bai nhap {TAG}", None, owner=user_id(PARENT))
        parent, other, admin, second = (sign_in(url, email) for email in (PARENT, OTHER, ADMIN, SECOND))
        admin_checks(url, admin, second, parent, other)
        child_checks(parent, subjects, lesson, other_lesson, draft)


def main():
    try:
        with tempfile.TemporaryDirectory(prefix="safelearn-private-mail-") as temporary:
            checks(free_url(), Path(temporary))
    finally:
        emails = ", ".join(f"N'{email}'" for email in EMAILS)
        codes = ", ".join(f"N'{code}'" for code in CODES)
        ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({emails})"
        kids = f"SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids})"
        lessons = f"SELECT Id FROM dbo.Lessons WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code IN ({codes}))"
        quizzes = f"SELECT Id FROM dbo.Quizzes WHERE LessonId IN ({lessons})"
        for statement in (
                f"DELETE FROM dbo.QuizAttemptAnswers WHERE QuizId IN ({quizzes});", f"DELETE FROM dbo.QuizAttempts WHERE QuizId IN ({quizzes});",
                f"DELETE FROM dbo.Assignments WHERE QuizId IN ({quizzes}) OR LessonId IN ({lessons});", f"DELETE FROM dbo.QuizQuestions WHERE QuizId IN ({quizzes});",
                f"DELETE FROM dbo.Quizzes WHERE Id IN ({quizzes});", f"DELETE FROM dbo.QuestionOptions WHERE QuestionId IN (SELECT Id FROM dbo.Questions WHERE LessonId IN ({lessons}));",
                f"DELETE FROM dbo.Questions WHERE LessonId IN ({lessons});",
                *[f"DELETE FROM dbo.{table} WHERE LessonId IN ({lessons});" for table in ("LessonActivities", "Favorites", "LessonContents")],
                f"DELETE FROM dbo.Lessons WHERE Id IN ({lessons});", f"DELETE FROM dbo.Notifications WHERE UserId IN ({ids});",
                f"DELETE FROM dbo.TimeLimitPolicies WHERE ChildProfileId IN ({kids});",
                *[f"DELETE FROM dbo.{table} WHERE ChildProfileId IN ({kids});" for table in ("DailyUsages", "LearningSessions", "Streaks", "SubjectProgresses", "UserConsents")],
                f"DELETE FROM dbo.ChildProfiles WHERE ParentId IN ({ids});", f"DELETE FROM dbo.SubjectGrades WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code IN ({codes}));",
                f"DELETE FROM dbo.Subjects WHERE Code IN ({codes});", f"DELETE FROM dbo.AuditLogs WHERE ActorId IN ({ids}) OR EntityId IN ({ids});",
                f"DELETE FROM dbo.LoginHistories WHERE UserNameTried IN ({emails});", f"DELETE FROM dbo.Users WHERE Email IN ({emails});"):
            sql(statement)
        for url in files:
            if url.startswith("/uploads/"):
                (smoke.ROOT / "wwwroot" / url.lstrip("/")).unlink(missing_ok=True)
        check(sql(f"SELECT COUNT(*) FROM dbo.Users WHERE Email IN ({emails});") == "0", "generated data is cleaned up")
    print(f"RESULT {smoke.checks}/{smoke.checks} passed (QA report {REPORT})")


if __name__ == "__main__":
    main()
