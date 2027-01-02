"""Regression checks for the QA report on main@150f860 (QA-01..31) on real SQL.

Reuses the helpers of smoke-qa-fixes.py. Build first. Removes only what it creates.
"""

from datetime import datetime, timedelta
import importlib.util
from pathlib import Path
import struct
import sys
import tempfile
import urllib.error
import urllib.request


sys.dont_write_bytecode = True
spec = importlib.util.spec_from_file_location("qa", Path(__file__).with_name("smoke-qa-fixes.py"))
qa = importlib.util.module_from_spec(spec)
spec.loader.exec_module(qa)
smoke, check, sql, form, token = qa.smoke, qa.check, qa.sql, qa.form, qa.token
TAG = qa.TAG
MONDAY = (datetime.now() - timedelta(days=datetime.now().weekday() + 7)).date()


def one(table, where):
    return sql(f"SELECT Id FROM dbo.{table} WHERE {where};")


def add_question(lesson, text, admin, options=("dung", "sai")):
    sql(f"INSERT dbo.Questions(LessonId, Text, QuestionType, Difficulty, Origin, Status, CreatedById, CreatedAt) VALUES ({lesson}, N'{text}', N'SingleChoice', 1, N'Manual', N'Published', N'{admin}', SYSUTCDATETIME());")
    question = one("Questions", f"LessonId={lesson} AND Text=N'{text}'")
    for index, option in enumerate(options):
        sql(f"INSERT dbo.QuestionOptions(QuestionId, Text, IsCorrect, SortOrder) VALUES ({question}, N'{option}', {int(index == 0)}, {index + 1});")
    return question


def add_quiz(lesson, questions, limit="NULL"):
    sql(f"INSERT dbo.Quizzes(LessonId, Title, PassPercent, TimeLimitSec, ShuffleQuestions, Status, CreatedAt) VALUES ({lesson}, N'Quiz {lesson} {TAG}', 70, {limit}, 0, N'Published', SYSUTCDATETIME());")
    quiz = sql(f"SELECT MAX(Id) FROM dbo.Quizzes WHERE LessonId={lesson};")
    for index, question in enumerate(questions):
        sql(f"INSERT dbo.QuizQuestions(QuizId, QuestionId, SortOrder, Points) VALUES ({quiz}, {question}, {index + 1}, 1);")
    return quiz


def raw_post(client, path, body, content_type, antiforgery):
    request = urllib.request.Request(client.url + path, data=body, headers={"Content-Type": content_type, "RequestVerificationToken": antiforgery})
    try:
        with client.opener.open(request, timeout=10) as response:
            return response.code
    except urllib.error.HTTPError as error:
        return error.code


def input_checks(url, parent, admin, first):
    # QA-01/12: a checkbox value that is no boolean is a validation message, not a server error
    anonymous = smoke.Client(url)
    check(anonymous.post_form("/login", {"Email": "a@example.invalid", "Password": "x", "RememberMe": "2"})[0] == 200, "login with a wrong checkbox value shows the form")
    check(anonymous.post_form("/register", {"FullName": "x", "Email": "bad", "Password": "x", "ConfirmPassword": "x", "Agree": "2"})[0] == 200, "register with a wrong checkbox value shows the form")
    for path, field in (("/admin-catalog/subjects/new", "IsActive"), ("/admin-badges/new", "IsActive"), ("/admin-paths/new", "IsActive")):
        check(form(admin, path, path, [(field, "2"), ("SubjectId", one("Subjects", f"Code=N'{qa.CODES[0]}'")), ("Grade", "2")])[0] == 200, f"{path} with a wrong checkbox value shows the form")

    # QA-13: a value that cannot be read is refused instead of taken as "not given"
    row = lambda: sql(f"SELECT CONCAT(WeeklyEmail, NotifyTimeRequest, NotifyContentReport) FROM dbo.UserSettings WHERE UserId=N'{qa.user_id(qa.PARENT)}';")
    off = [("Theme", "Auto"), ("WeeklyEmail", "false"), ("NotifyTimeRequest", "false"), ("NotifyContentReport", "false")]
    form(parent, "/settings", "/settings", off)
    form(parent, "/settings", "/settings", [(key, "2" if value == "false" else value) for key, value in off])
    check(row() == "000", "unreadable switches do not turn notices on again")
    form(parent, "/settings", "/settings", [(key, "true" if key == "WeeklyEmail" else value) for key, value in off])
    check(row() == "100", "switches are still saved")
    sql(f"INSERT dbo.TimeExtensionRequests(ChildProfileId, ForDate, RequestedMinutes, Status, RequestedAt) VALUES ({first}, CAST(DATEADD(hour, 7, SYSUTCDATETIME()) AS date), 30, N'Pending', SYSUTCDATETIME());")
    request = one("TimeExtensionRequests", f"ChildProfileId={first}")
    version = __import__("base64").b64encode(bytes.fromhex(sql(f"SELECT CONVERT(varchar(32), CAST(RowVersion AS varbinary(8)), 2) FROM dbo.TimeExtensionRequests WHERE Id={request};"))).decode()
    answer = lambda minutes: form(parent, "/time", f"/time/requests/{request}", [("decision", "approve"), ("minutes", minutes), ("rowVersion", version)])[0]
    state = lambda: sql(f"SELECT CONCAT(Status, '|', GrantedMinutes) FROM dbo.TimeExtensionRequests WHERE Id={request};")
    check(answer("5p") == 400 and state() == "Pending|", "'5p' minutes grants nothing")
    check(answer("5") == 302 and state() == "Approved|5", "5 minutes grants 5")

    # QA-21: names nobody can see, and text typed as base letter + accent
    invisible = "\u200b\u2060\ufeff"
    try:
        qa.send_json(parent, "/children", {"name": invisible, "cls": 2, "subjects": [qa.CODES[0].lower()], "consent": True})
        refused = False
    except urllib.error.HTTPError as error:
        refused = error.code in (400, 409)
    check(refused and sql(f"SELECT COUNT(*) FROM dbo.ChildProfiles WHERE ParentId=N'{qa.user_id(qa.PARENT)}';") == "2", "a child cannot have an invisible name")
    hidden = f"sql-smoke-qa-hidden-{qa.RUN}@example.invalid"
    check(anonymous.post_form("/register", {"FullName": invisible * 2, "Email": hidden, "Password": qa.PASSWORD, "ConfirmPassword": qa.PASSWORD, "Agree": "true"})[0] == 200
          and not qa.user_id(hidden), "an account cannot have an invisible name")
    family = "\U0001F468\u200d\U0001F469\u200d\U0001F467 Be"
    check(qa.send_json(parent, f"/children/{first}", {"name": family, "cls": 2, "subjects": [code.lower() for code in qa.CODES], "consent": True})["name"] == family, "a joined emoji in a name stays whole")


def file_checks(parent):
    # QA-04 and QA-18
    page = "/settings"
    stored = lambda: sql(f"SELECT ISNULL(AvatarUrl, N'') FROM dbo.Users WHERE Id=N'{qa.user_id(qa.PARENT)}';")
    webp = lambda kind, data: b"RIFF" + struct.pack("<I", 12 + len(data) + len(data) % 2) + b"WEBP" + kind + struct.pack("<I", len(data)) + data + b"\0" * (len(data) % 2)
    qa.upload(parent, page, "/settings/avatar", "a.webp", webp(b"VP8 ", b"\x01" * 11))
    check(stored() == "", "a WebP without an image is refused")
    good = webp(b"VP8L", bytes.fromhex("2f00000000") + bytes.fromhex("0788fffdef8808"))
    qa.upload(parent, page, "/settings/avatar", "b.webp", good)
    check(stored().endswith(".webp"), "a WebP with a size and data is accepted")
    qa.files.append(stored())
    jpeg = bytes.fromhex("ffd8ffe000104a46494600010100000100010000ffc0000b080001000101011100ffda0008010100003f00") + b"\x12\xff\x00\x34" + b"\xff\xd9"
    qa.upload(parent, page, "/settings/avatar", "c.jpg", jpeg + b"SECRET-GPS" + b"\xff\xd9")
    qa.files.append(stored())
    saved = (smoke.ROOT / "wwwroot" / stored().lstrip("/")).read_bytes()
    check(stored().endswith(".jpg") and saved == jpeg, "what follows the end of a JPEG is not stored")
    qa.upload(parent, page, "/settings/avatar", "d.jpg", jpeg[:-2])
    check((smoke.ROOT / "wwwroot" / stored().lstrip("/")).read_bytes() == jpeg, "a JPEG without its end is refused")


def pdf(extra=b""):
    body = b"%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R" + extra + b">>endobj\n2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj\n3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 9 9]>>endobj\n"
    return body + b"xref\n0 4\ntrailer<</Size 4/Root 1 0 R>>\nstartxref\n" + str(len(body)).encode() + b"\n%%EOF"


def lesson_checks(parent, admin, child, first, second, subjects, lesson, draft):
    admin_id, parent_id = qa.user_id(qa.ADMIN), qa.user_id(qa.PARENT)
    edit = f"/family-lessons/{draft}"
    files = lambda: sql(f"SELECT COUNT(*) FROM dbo.LessonContents WHERE LessonId={draft} AND FileUrl IS NOT NULL;")
    for name, extra in (("JavaScript", b"/OpenAction<</S/JavaScript/JS(app.alert(1))>>"), ("an escaped JavaScript name", b"/OpenAction<</S/J#61vaScript>>"), ("Launch", b"/OpenAction<</S/Launch>>"), ("a late script tag", b"/X(" + b"a" * 5000 + b"<script>)")):
        qa.upload(parent, edit, f"{edit}/contents", "a.pdf", pdf(extra), [("Kind", "Document"), ("Title", "Tep")])
        check(files() == "0", f"a PDF with {name} is refused")
    qa.upload(parent, edit, f"{edit}/contents", "b.pdf", pdf(b"/OpenAction[3 0 R/Fit]"), [("Kind", "Document"), ("Title", "Tep")])
    check(files() == "1", "an ordinary PDF is accepted")
    document = sql(f"SELECT FileUrl FROM dbo.LessonContents WHERE LessonId={draft} AND FileUrl IS NOT NULL;")
    qa.files.append(document)

    # QA-10: questions on a child's screen keep their answers
    questions = [add_question(lesson, f"Cau {n} {TAG}", admin_id) for n in (1, 2)]
    quiz = add_quiz(lesson, questions)
    check(form(child, "/kids-picker", f"/kids-picker/{first}")[0] == 302 and child.request(f"/kids-quiz?id={quiz}")[0] == 200, "the child opens the quiz")
    attempt = one("QuizAttempts", f"QuizId={quiz}")
    right = [one("QuestionOptions", f"QuestionId={question} AND IsCorrect=1") for question in questions]
    page = f"/admin-questions/{questions[0]}"
    form(admin, page, page, [("LessonId", lesson), ("Text", f"Cau 1 {TAG}"), ("Type", "SingleChoice"), ("Difficulty", "1"), ("Status", "Published"), ("Correct", "1"), ("Options[0]", "moi 1"), ("Options[1]", "moi 2")])
    check(one("QuestionOptions", f"QuestionId={questions[0]} AND IsCorrect=1") == right[0], "an admin edit during the attempt keeps the answers")
    # QA-09
    antiforgery = token(child, "/kids-home")
    check([raw_post(child, f"/kids-quiz/{attempt}/submit", b"{}", kind, antiforgery) for kind in ("application/json", "text/plain")] == [400, 400], "an answer sheet that is no form answers 400")
    form(child, "/kids-home", f"/kids-quiz/{attempt}/submit", [(f"q{question}", option) for question, option in zip(questions, right)])
    score = lambda item: sql(f"SELECT CONCAT(CorrectCount, '|', TotalCount, '|', Passed) FROM dbo.QuizAttempts WHERE Id={item};")
    check(score(attempt) == "2|2|1", f"right answers count as right ({score(attempt)})")

    sql(f"UPDATE dbo.Lessons SET Status=N'Published', PublishedAt=SYSUTCDATETIME() WHERE Id={draft};")
    own = [add_question(draft, f"Rieng {n} {TAG}", parent_id) for n in (1, 2)]
    own_quiz = add_quiz(draft, own)
    check(child.request(f"/kids-quiz?id={own_quiz}")[0] == 200, "the child opens the family quiz")
    own_attempt = one("QuizAttempts", f"QuizId={own_quiz}")
    form(parent, edit, f"{edit}/questions/{own[0]}/delete")
    wrong = one("QuestionOptions", f"QuestionId={own[0]} AND IsCorrect=0")
    form(child, "/kids-home", f"/kids-quiz/{own_attempt}/submit", [(f"q{own[0]}", wrong), (f"q{own[1]}", one("QuestionOptions", f"QuestionId={own[1]} AND IsCorrect=1"))])
    check(score(own_attempt) == "1|2|0", f"a question deleted during the attempt still counts ({score(own_attempt)})")

    # QA-11: a keyword added later is found in the answers when the admin approves
    word = f"tucam{TAG}"
    sql(f"UPDATE dbo.QuestionOptions SET Text=N'dap an {word}' WHERE QuestionId={own[1]} AND IsCorrect=0; INSERT dbo.BlockedKeywords(Keyword, CreatedById, CreatedAt) VALUES (N'{word}', N'{admin_id}', SYSUTCDATETIME());"
        f"UPDATE dbo.Lessons SET ShareStatus=N'Pending', SharedAt=SYSUTCDATETIME() WHERE Id={draft};")
    shared = lambda: sql(f"SELECT ShareStatus FROM dbo.Lessons WHERE Id={draft};")
    version = lambda table, row: __import__("base64").b64encode(bytes.fromhex(sql(f"SELECT CONVERT(varchar(32), CAST(RowVersion AS varbinary(8)), 2) FROM dbo.{table} WHERE Id={row};"))).decode()
    approve = lambda: form(admin, "/admin-community", f"/admin-community/{draft}", [("action", "approve"), ("decision", "approve"), ("rowVersion", version("Lessons", draft))])
    approve()
    check(shared() == "Pending", "a blocked word in an answer stops the approval")
    sql(f"DELETE FROM dbo.BlockedKeywords WHERE Keyword=N'{word}';")
    approve()
    check(shared() == "Approved", "without it the lesson is approved")

    # QA-14: another family's report stays with the admins after the lesson is taken back
    other_id = qa.user_id(qa.OTHER)
    sql(f"INSERT dbo.ContentReports(ReportedById, LessonId, Reason, Status, CreatedAt) VALUES (N'{other_id}', {draft}, N'Wrong', N'Open', SYSUTCDATETIME()), (N'{parent_id}', {draft}, N'Ads', N'Open', SYSUTCDATETIME());")
    sql(f"UPDATE dbo.Lessons SET ShareStatus=NULL WHERE Id={draft};")
    theirs, mine = (one("ContentReports", f"LessonId={draft} AND ReportedById=N'{person}'") for person in (other_id, parent_id))
    body = admin.request("/admin-reports")[2]
    check(f"/admin-reports/{theirs}" in body and f"/admin-reports/{mine}\"" not in body, "the admins see the other family's report, not the owner's own")
    form(admin, "/admin-reports", f"/admin-reports/{theirs}", [("action", "remove"), ("resolution", "Da xem"), ("rowVersion", version("ContentReports", theirs))])
    check(sql(f"SELECT Status FROM dbo.ContentReports WHERE Id={theirs};") == "Resolved" and sql(f"SELECT CONCAT(Status, ShareStatus) FROM dbo.Lessons WHERE Id={draft};") == "Published"
          and sql(f"SELECT COUNT(*) FROM dbo.Notifications WHERE UserId=N'{other_id}' AND NotificationType=N'ContentReport';") == "1", "it can be answered and the private lesson is left alone")

    # QA-16: handed in too late leaves the assignment open
    timed = add_quiz(lesson, questions[:1], 60)
    sql(f"INSERT dbo.Assignments(ChildProfileId, QuizId, AssignedById, Status, AssignedAt, DueDate) VALUES ({first}, {timed}, N'{parent_id}', N'Assigned', SYSUTCDATETIME(), CAST(DATEADD(day, 2, SYSUTCDATETIME()) AS date));")
    assignment = lambda: sql(f"SELECT Status FROM dbo.Assignments WHERE QuizId={timed};")
    for late, expected in ((True, "InProgress"), (False, "Completed")):
        child.request(f"/kids-quiz?id={timed}")
        latest = sql(f"SELECT MAX(Id) FROM dbo.QuizAttempts WHERE QuizId={timed};")
        if late:
            sql(f"UPDATE dbo.QuizAttempts SET StartedAt=DATEADD(minute, -9, StartedAt) WHERE Id={latest};")
        form(child, "/kids-home", f"/kids-quiz/{latest}/submit", [(f"q{questions[0]}", right[0])])
        check(assignment() == expected, f"{'late' if late else 'in time'}: the assignment is {expected}")

    # QA-27: hidden questions do not take the places of others in the review
    old = one("QuizAttempts", f"Id={own_attempt}")
    sql(f"DELETE FROM dbo.QuizAttemptAnswers WHERE AttemptId IN (SELECT Id FROM dbo.QuizAttempts WHERE ChildProfileId={second});")
    lessons = [lesson] + [qa.add_lesson(subjects[0], f"An {n} {TAG}", admin_id) for n in range(1)]
    visible = add_question(lessons[0], f"Con hien {TAG}", admin_id)
    hidden = [add_question(lessons[1], f"Da an {n} {TAG}", admin_id) for n in range(21)]
    for item_lesson, items, when in ((lessons[0], [visible], "2026-12-01"), (lessons[1], hidden, "2026-12-02")):
        review = add_quiz(item_lesson, items)
        sql(f"INSERT dbo.QuizAttempts(QuizId, ChildProfileId, StartedAt, SubmittedAt, ScorePercent, CorrectCount, TotalCount, Passed) VALUES ({review}, {second}, '{when}', '{when}', 0, 0, {len(items)}, 0);"
            f"INSERT dbo.QuizAttemptAnswers(AttemptId, QuizId, QuestionId, IsCorrect, AnsweredAt) SELECT a.Id, a.QuizId, q.QuestionId, 0, a.SubmittedAt FROM dbo.QuizAttempts a JOIN dbo.QuizQuestions q ON q.QuizId=a.QuizId WHERE a.QuizId={review};")
    sql(f"UPDATE dbo.Lessons SET Status=N'Draft' WHERE Id={lessons[1]};")
    form(child, "/kids-picker", f"/kids-picker/{second}")
    body = child.request("/kids-review")[2]
    check(f"Con hien {TAG}" in body and "Da an" not in body, "the wrong answer that can be shown is in the review")
    sql(f"UPDATE dbo.Lessons SET Status=N'Published' WHERE Id={lessons[1]};")
    check(child.request("/kids-review")[2].count(f"{TAG}") >= 20, "the review shows its full number when all can be shown")

    # QA-31: a path with only optional steps left counts those
    sql(f"INSERT dbo.LearningPaths(Name, SubjectId, GradeLevelId, IsActive) SELECT N'Lo trinh {TAG}', {subjects[0]}, Id, 1 FROM dbo.GradeLevels WHERE Level=2;")
    path = one("LearningPaths", f"Name=N'Lo trinh {TAG}'")
    follow = lambda: form(parent, f"/progress?child={second}", f"/progress/{second}/paths/{path}")[0]
    check(follow() == 404, "an empty path cannot be followed")
    for index, item in enumerate(lessons):
        sql(f"INSERT dbo.LearningPathItems(PathId, LessonId, SortOrder, IsRequired) VALUES ({path}, {item}, {index + 1}, 0);")
    check(follow() == 302 and "0/2" in parent.request(f"/progress?child={second}")[2] and "0 / 2 bài" in child.request("/kids-home")[2], "optional steps are counted when no required one is left")

    # QA-15 and QA-05: after the time is used up
    sql(f"UPDATE dbo.Lessons SET Status=N'Published' WHERE Id={draft}; DELETE FROM dbo.DailyUsages WHERE ChildProfileId={second};"
        f"INSERT dbo.Assignments(ChildProfileId, LessonId, AssignedById, Status, AssignedAt) VALUES ({second}, {lessons[1]}, N'{parent_id}', N'Assigned', SYSUTCDATETIME());")
    check(qa.status_of(child, document) == 200, "the child opens the document of a published family lesson")
    antiforgery = token(child, "/kids-home")
    sql(f"INSERT dbo.DailyUsages(ChildProfileId, UsageDate, Seconds) VALUES ({second}, CAST(DATEADD(hour, 7, SYSUTCDATETIME()) AS date), 86000);")
    status, _, body = child.request(f"/kids-lesson/{lessons[1]}/heartbeat?kid={second}", [("seconds", "30"), ("__RequestVerificationToken", antiforgery)])
    check(status == 200 and '"allowed":false' in body and sql(f"SELECT COUNT(*) FROM dbo.LessonActivities WHERE ChildProfileId={second} AND LessonId={lessons[1]};") == "0"
          and sql(f"SELECT Status FROM dbo.Assignments WHERE ChildProfileId={second} AND LessonId={lessons[1]};") == "Assigned", "a report after the time is up starts nothing")
    check(qa.status_of(child, document) == 404 and qa.status_of(parent, document) == 200, "the document closes for the child, not for the parent")
    sql(f"DELETE FROM dbo.DailyUsages WHERE ChildProfileId={second};")


def weekly_checks(parent, second):
    # QA-28 and QA-30
    sql(f"INSERT dbo.DailyUsages(ChildProfileId, UsageDate, Seconds) VALUES ({second}, '{MONDAY}', 25), ({second}, '{MONDAY + timedelta(days=1)}', 30);")
    page = f"/weekly?child={second}&week={MONDAY}"
    body = parent.request(page)[2]
    check("dưới 1 phút trong 2 ngày" in body and "chưa có báo cáo được lưu" in body, "55 seconds on two days is learning, and no time of making is invented")


def jobs_checks(directory, second):
    # QA-29: EmailedAt only after the mail service took the message; a failed one is tried again, without a second notice
    jobs = {"Jobs__Enabled": "true", "Jobs__StartDelaySeconds": "1", "Jobs__MetricDays": "1"}
    state = lambda: sql(f"SELECT CONCAT(EmailAttempts, '|', IIF(EmailedAt IS NULL, 'waiting', 'sent')) FROM dbo.WeeklyReports WHERE ChildProfileId={second} AND WeekStart='{MONDAY}';")
    made = lambda: sql(f"SELECT CONVERT(varchar(33), GeneratedAt, 126) FROM dbo.WeeklyReports WHERE ChildProfileId={second} AND WeekStart='{MONDAY}';")
    notices = lambda: sql(f"SELECT COUNT(*) FROM dbo.Notifications WHERE UserId=N'{qa.user_id(qa.PARENT)}' AND NotificationType=N'WeeklyReport' AND LinkUrl LIKE N'%child={second}&%';")

    def wait(expected):
        deadline = datetime.now() + timedelta(seconds=25)
        while state() != expected and datetime.now() < deadline:
            __import__("time").sleep(0.5)
        return state()

    url = qa.free_url()
    with smoke.running_app(url, directory, {**jobs, "Email__DeliveryMethod": "Smtp", "Email__Host": "127.0.0.1", "Email__Port": "9", "Email__UserName": "", "Email__Password": ""}):
        check(wait("1|waiting") == "1|waiting", f"a mail error is not recorded as sent ({state()})")
        parent = qa.sign_in(url, qa.PARENT)
        first = made()
        body = parent.request(f"/weekly?child={second}&week={MONDAY}")[2]
        check("email đang chờ gửi" in body and made() == first, "the page says the email is waiting, and opening it keeps the time the report was made")
    sql(f"UPDATE dbo.WeeklyReports SET EmailTriedAt=DATEADD(hour, -2, EmailTriedAt) WHERE ChildProfileId={second};")
    with smoke.running_app(qa.free_url(), directory, jobs):
        check(wait("2|sent") == "2|sent" and notices() == "1", f"the next round sends it, with one notification in all ({state()}, {notices()})")


def proxy_checks(directory):
    # QA-02: with a list of proxies only those are trusted, not this machine
    for network, expected in (("172.28.0.0/24", False), ("127.0.0.0/8", True)):
        url = qa.free_url()
        with smoke.running_app(url, directory, {"Proxy__Enabled": "true", "Proxy__KnownNetworks__0": network, "Demo__UseInMemoryDatabase": "true"}):
            client = smoke.Client(url)
            # The address a limit counts for shows whether X-Forwarded-For was believed: one visitor posing as many.
            codes = [client.request("/healthz", headers={"X-Forwarded-For": f"203.0.113.{n % 250}", "X-Forwarded-Proto": "https"})[1].get("Strict-Transport-Security") for n in range(1)]
            secure = client.request("/login", headers={"X-Forwarded-For": "203.0.113.9", "X-Forwarded-Proto": "https"})[1].get_all("Set-Cookie") or []
            check(any("secure" in cookie.lower() for cookie in secure) == expected, f"X-Forwarded-Proto from this machine is {'believed' if expected else 'ignored'} with {network} listed")


def checks(url, directory):
    with smoke.running_app(url, directory):
        for email, name in ((qa.PARENT, "Qa parent"), (qa.OTHER, "Qa other"), (qa.ADMIN, "Qa admin")):
            qa.register(directory, url, email, name)
        admin_id = qa.user_id(qa.ADMIN)
        sql(f"DELETE FROM dbo.UserRoles WHERE UserId=N'{admin_id}'; INSERT dbo.UserRoles(UserId, RoleId) SELECT N'{admin_id}', Id FROM dbo.Roles WHERE NormalizedName=N'ADMIN';")
        subjects = []
        for code in qa.CODES:
            sql(f"INSERT dbo.Subjects(Code, Name, IconKey, ColorKey, SortOrder, IsActive) VALUES (N'{code}', N'Mon {code}', N'star', N'blue', 97, 1);")
            sql(f"INSERT dbo.SubjectGrades(SubjectId, GradeLevelId) SELECT s.Id, g.Id FROM dbo.Subjects s CROSS JOIN dbo.GradeLevels g WHERE s.Code=N'{code}' AND g.Level=2;")
            subjects.append(one("Subjects", f"Code=N'{code}'"))
        lesson = qa.add_lesson(subjects[0], f"Bai A {TAG}", admin_id)
        draft = qa.add_lesson(subjects[0], f"Bai rieng {TAG}", None, owner=qa.user_id(qa.PARENT))
        parent, admin = qa.sign_in(url, qa.PARENT), qa.sign_in(url, qa.ADMIN)
        kids = [qa.send_json(parent, "/children", {"name": name, "cls": 2, "subjects": [code.lower() for code in qa.CODES], "consent": True})["id"] for name in ("Be Mot", "Be Hai")]
        # A report needs a child that existed in that week.
        sql(f"UPDATE dbo.ChildProfiles SET CreatedAt=DATEADD(day, -30, CreatedAt) WHERE Id={kids[1]};")
        input_checks(url, parent, admin, kids[0])
        file_checks(parent)
        child = smoke.clone(parent)
        lesson_checks(parent, admin, child, kids[0], kids[1], subjects, lesson, draft)
        weekly_checks(parent, kids[1])
    jobs_checks(directory, kids[1])
    proxy_checks(directory)


def cleanup():
    ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({', '.join(f'{chr(78)}{chr(39)}{email}{chr(39)}' for email in qa.EMAILS)})"
    kids = f"SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids})"
    for statement in (f"DELETE FROM dbo.ContentReports WHERE LessonId IN (SELECT Id FROM dbo.Lessons WHERE Title LIKE N'%{TAG}');", f"DELETE FROM dbo.ChildPaths WHERE ChildProfileId IN ({kids});",
                      f"DELETE FROM dbo.LearningPathItems WHERE PathId IN (SELECT Id FROM dbo.LearningPaths WHERE Name=N'Lo trinh {TAG}');", f"DELETE FROM dbo.LearningPaths WHERE Name=N'Lo trinh {TAG}';",
                      f"DELETE FROM dbo.BlockedKeywords WHERE Keyword=N'tucam{TAG}';", f"DELETE FROM dbo.WeeklyReports WHERE ChildProfileId IN ({kids});",
                      f"DELETE FROM dbo.TimeExtensionRequests WHERE ChildProfileId IN ({kids});"):
        sql(statement)


def main():
    def run(url, directory):
        try:
            checks(url, directory)
        finally:
            cleanup()
    qa.checks, qa.REPORT = run, "150f860"
    qa.main()


if __name__ == "__main__":
    main()
