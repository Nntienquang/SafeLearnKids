"""AI for parents on real SQL with a local fake Gemini/Anthropic API (no real key, no cost, no internet):
the parent's own key (checked, encrypted, never shown or logged), free credits and credit packs on the system key
(simulated checkout), and "AI gợi ý câu hỏi" in the family lesson editor that uses them in that order.
Also runs the app without a system key (packs not sold, offline helper). Build first. Removes everything it creates.
"""

from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import urllib.parse
import uuid


sys.dont_write_bytecode = True
# Windows keeps environment names upper-cased in os.environ, so an inherited AI__APIKEY would sit next to the
# Ai__ApiKey this test sets and the app could read either. The test decides the AI settings itself.
for name in [name for name in os.environ if name.upper().startswith("AI__")]:
    del os.environ[name]
family_spec = importlib.util.spec_from_file_location("family_smoke", Path(__file__).with_name("smoke-family.py"))
family = importlib.util.module_from_spec(family_spec)
family_spec.loader.exec_module(family)
smoke = family.smoke
check, sql = smoke.check, smoke.sql
form, register, add_child, lesson_form, lesson_id = family.form, family.register, family.add_child, family.lesson_form, family.lesson_id

RUN = uuid.uuid4().hex
PARENT = f"sql-smoke-pai-parent-{RUN}@example.invalid"
OTHER = f"sql-smoke-pai-other-{RUN}@example.invalid"
family.PASSWORD = PASSWORD = f"PaiTest1{RUN}"
CODE = f"PA{RUN[:8].upper()}"
family.KEY = CODE.lower()
TAG = RUN[:6]
SYSTEM_KEY = f"AIzaSystemFake{RUN}"
PARENT_KEY = f"AIzaParentFake{RUN}"
BAD_KEY = f"AIzaRevokedFake{RUN}"
CLAUDE_BAD = f"sk-ant-fake-bad-{RUN}"
BUSY_KEY = f"AIzaBusyFake{RUN}"
calls = []
mode = {"fail_for": None}


def suggestion_reply():
    payload = {"questions": [
        {"text": f"Cau AI {i} {TAG}", "type": "SingleChoice", "difficulty": 1, "explanation": f"Giai thich AI {i}", "options": ["Mot", "Hai", "Ba"], "correct": 1}
        for i in (1, 2, 3)]}
    return {"candidates": [{"content": {"parts": [{"text": json.dumps(payload)}]}, "finishReason": "STOP"}], "modelVersion": "gemini-fake"}


class Fake(BaseHTTPRequestHandler):
    """Gemini's model list and generateContent, and Anthropic's model list, enough for key checks and suggestions."""

    def log_message(self, *args):
        pass

    def reply(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        path = urllib.parse.urlsplit(self.path).path
        if path == "/v1beta/models":
            key = self.headers.get("x-goog-api-key")
            calls.append(("check", key))
            if key == BUSY_KEY:
                return self.reply(503, {"error": {"message": "overloaded"}})
            return self.reply(200, {"models": []}) if key in (SYSTEM_KEY, PARENT_KEY) else self.reply(400, {"error": {"message": "API key not valid"}})
        if path == "/v1/models":
            # Ai:BaseUrl serves the system's Gemini: an Anthropic key arriving here would be a leak (BUG-019).
            calls.append(("leak", self.headers.get("x-api-key")))
            return self.reply(401, {})
        if path == "/anthropic/v1/models":
            calls.append(("check", self.headers.get("x-api-key")))
            return self.reply(401, {"type": "error", "error": {"type": "authentication_error", "message": "invalid x-api-key"}})
        self.reply(404, {})

    def do_POST(self):
        self.rfile.read(int(self.headers.get("Content-Length", "0")))
        key = self.headers.get("x-goog-api-key")
        calls.append(("generate", key))
        if not urllib.parse.urlsplit(self.path).path.endswith(":generateContent"):
            return self.reply(404, {})
        if mode["fail_for"] == key:
            return self.reply(500, {"error": {"message": "fake failure"}})
        self.reply(200, suggestion_reply())


def generated_with():
    used = [key for kind, key in calls if kind == "generate"]
    return used[-1] if used else None


def checks(url, directory, fake_url):
    overrides = {"Ai__ApiKey": SYSTEM_KEY, "Ai__Provider": "Gemini", "Ai__Model": "gemini-fake", "Ai__BaseUrl": fake_url,
                 "Ai__AnthropicBaseUrl": fake_url + "/anthropic"}
    logs = []
    with smoke.running_app(url, directory, overrides, logs=logs):
        check(sql("SELECT CASE WHEN OBJECT_ID(N'dbo.ParentAiAccounts') IS NOT NULL AND OBJECT_ID(N'dbo.AiCreditOrders') IS NOT NULL "
                  "AND OBJECT_ID(N'dbo.AiUsageLogs') IS NOT NULL THEN 1 ELSE 0 END;") == "1", "the app creates the parent AI tables at startup")
        register(directory, url, PARENT, "AI parent")
        register(directory, url, OTHER, "AI other")
        parent_id = sql(f"SELECT Id FROM dbo.Users WHERE Email=N'{PARENT}';")
        sql(f"INSERT dbo.Subjects(Code, Name, IconKey, ColorKey, SortOrder, IsActive) VALUES (N'{CODE}', N'Mon AI {TAG}', N'star', N'blue', 92, 1);")
        sql(f"INSERT dbo.SubjectGrades(SubjectId, GradeLevelId) SELECT s.Id, g.Id FROM dbo.Subjects s CROSS JOIN dbo.GradeLevels g WHERE s.Code=N'{CODE}' AND g.Level=2;")
        subject = sql(f"SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}';")

        anonymous = smoke.Client(url)
        check(anonymous.request("/ai-settings")[0] == 302, "PAI-01 the AI page needs a signed-in parent")
        parent, other = smoke.Client(url), smoke.Client(url)
        for client, email in ((parent, PARENT), (other, OTHER)):
            check(client.post_form("/login", {"Email": email, "Password": PASSWORD})[0] == 302, f"{email.split('-')[3]} signs in")
        add_child(parent, "Be AI")
        add_child(other, "Be Khac")
        parent, other = smoke.Devices(parent), smoke.Devices(other)

        credits = lambda: sql(f"SELECT Credits FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}';")
        status, _, body = parent.request("/ai-settings")
        check(status == 200 and "Trợ lý AI" in body and "5 lượt" in body and credits() == "5" and "Gói gia đình" in body,
              "PAI-02 a parent opens 'Trợ lý AI': 5 free credits, no key, packs for sale")
        check('href="/ai-settings"' in parent.request("/parent-home")[2], "PAI-03 the parent menu links to 'Trợ lý AI'")

        # A family lesson with a reading, to ask the AI about.
        title = f"Bai AI {TAG}"
        form(parent, "/family-lessons/new", "/family-lessons/new", lesson_form(subject, title))
        lesson = lesson_id(title)
        editor = f"/family-lessons/{lesson}"
        form(parent, editor, f"{editor}/contents", [("Kind", "Reading"), ("Title", "Doc"), ("Body", "Con meo co bon chan. Con ga co hai chan va hai canh.")])
        check("AI gợi ý câu hỏi từ bài đọc" in parent.request(editor)[2] and "Còn 5 lượt AI" in parent.request(editor)[2],
              "PAI-04 the lesson editor offers 'AI gợi ý câu hỏi' and says what it will use")

        # ---------- credits on the system key ----------
        suggest = f"{editor}/questions/suggest"
        form(parent, editor, suggest, [("count", "2")])
        body = parent.request(editor)[2]
        check(generated_with() == SYSTEM_KEY and credits() == "4" and f"Cau AI 1 {TAG}" in body and "Thêm câu này" in body and "đã dùng 1 lượt" in body,
              "PAI-05 without a key the AI uses the system key and one credit; drafts come back as forms")
        check(sql(f"SELECT COUNT(*) FROM dbo.Questions WHERE LessonId={lesson};") == "0", "PAI-06 drafts are not saved until the parent adds them")
        check(f"Cau AI 1 {TAG}" not in parent.request(editor)[2], "PAI-07 drafts are shown once")
        form(parent, editor, f"{editor}/questions", family.question(f"Cau AI 1 {TAG}", ["Mot", "Hai", "Ba"], 1, explanation="Giai thich AI 1"))
        check(sql(f"SELECT COUNT(*) FROM dbo.Questions WHERE LessonId={lesson} AND Status=N'Published';") == "1", "PAI-08 the parent adds a draft as a question")
        check(sql(f"SELECT Source + N'|' + CAST(Succeeded AS nvarchar) FROM dbo.AiUsageLogs WHERE ParentId=N'{parent_id}';") == "Credit|1", "PAI-09 the use is logged as a credit")

        mode["fail_for"] = SYSTEM_KEY
        form(parent, editor, suggest, [("count", "2")])
        check(credits() == "4" and "Lượt AI đã được hoàn lại" in parent.request(editor)[2], "PAI-10 when the AI fails the credit is given back")
        mode["fail_for"] = None

        # ---------- the parent's own key ----------
        form(parent, "/ai-settings", "/ai-settings/key", [("key", "abc")])
        form(parent, "/ai-settings", "/ai-settings/key", [("key", "AIza key with spaces 1234567890")])
        check(sql(f"SELECT COUNT(*) FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}' AND EncryptedKey IS NOT NULL;") == "0", "PAI-11 a key of the wrong shape is refused")
        form(parent, "/ai-settings", "/ai-settings/key", [("key", BAD_KEY)])
        check(sql(f"SELECT COUNT(*) FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}' AND EncryptedKey IS NOT NULL;") == "0"
              and "từ chối key này" in parent.request("/ai-settings")[2], "PAI-12 a key the provider rejects is not saved")
        form(parent, "/ai-settings", "/ai-settings/key", [("key", CLAUDE_BAD)])
        check(("check", CLAUDE_BAD) in calls and ("leak", CLAUDE_BAD) not in calls and sql(f"SELECT COUNT(*) FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}' AND EncryptedKey IS NOT NULL;") == "0",
              "PAI-13 an Anthropic key (sk-ant-) is checked against Anthropic, never the Gemini address, and refused when invalid (BUG-019)")
        form(parent, "/ai-settings", "/ai-settings/key", [("key", BUSY_KEY)])
        check(sql(f"SELECT COUNT(*) FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}' AND EncryptedKey IS NOT NULL;") == "0"
              and "Chưa kiểm tra được key" in parent.request("/ai-settings")[2], "PAI-13b a key the provider cannot check now (503) is not saved (BUG-018)")
        form(parent, "/ai-settings", "/ai-settings/key", [("key", PARENT_KEY)])
        stored = sql(f"SELECT EncryptedKey FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}';")
        check(stored not in ("", "NULL") and PARENT_KEY not in stored
              and sql(f"SELECT KeyHint + N'|' + KeyProvider FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}';") == f"{PARENT_KEY[-4:]}|Gemini",
              "PAI-14 a valid key is saved encrypted, with only its last 4 characters and provider in clear")
        body = parent.request("/ai-settings")[2]
        check(f"••••{PARENT_KEY[-4:]}" in body and PARENT_KEY not in body, "PAI-15 the page shows the key masked, never in full")
        form(parent, editor, suggest, [("count", "1")])
        check(generated_with() == PARENT_KEY and credits() == "4" and "key riêng" in parent.request(editor)[2], "PAI-16 with a key the AI uses it and no credit is spent")
        mode["fail_for"] = PARENT_KEY
        form(parent, editor, suggest, [("count", "1")])
        check(credits() == "4" and "bằng key riêng của bạn" in parent.request(editor)[2], "PAI-17 a failing own key says so and spends no credit")
        mode["fail_for"] = None
        check(sql(f"SELECT COUNT(*) FROM dbo.AuditLogs WHERE ActorId=N'{parent_id}' AND Action=N'SaveAiKey' AND Detail=N'Gemini';") == "1"
              and sql(f"SELECT COUNT(*) FROM dbo.AuditLogs WHERE Detail LIKE N'%Fake{RUN}%';") == "0", "PAI-18 the audit log names the provider, never the key")
        form(parent, "/ai-settings", "/ai-settings/key/delete")
        check(sql(f"SELECT COUNT(*) FROM dbo.ParentAiAccounts WHERE ParentId=N'{parent_id}' AND EncryptedKey IS NULL AND KeyHint IS NULL;") == "1",
              "PAI-19 the parent removes the key")
        form(parent, editor, suggest, [("count", "1")])
        check(generated_with() == SYSTEM_KEY and credits() == "3", "PAI-20 after removing the key credits are used again")
        # A saved key the server can no longer decrypt (keys rotated) does not turn into paid credits (BUG-020).
        sql(f"UPDATE dbo.ParentAiAccounts SET EncryptedKey=N'not-a-protected-value', KeyHint=N'xxxx', KeyProvider=N'Gemini' WHERE ParentId=N'{parent_id}';")
        calls.clear()
        form(parent, editor, suggest, [("count", "1")])
        check(credits() == "3" and generated_with() is None and "không còn đọc được" in parent.request(editor)[2], "PAI-20b an unreadable own key spends no credit and says so (BUG-020)")
        sql(f"UPDATE dbo.ParentAiAccounts SET EncryptedKey=NULL, KeyHint=NULL, KeyProvider=NULL WHERE ParentId=N'{parent_id}';")

        # ---------- out of credits ----------
        sql(f"UPDATE dbo.ParentAiAccounts SET Credits=0 WHERE ParentId=N'{parent_id}';")
        before = len(calls)
        form(parent, editor, suggest, [("count", "2")])
        check(len(calls) == before and credits() == "0" and "bộ gợi ý cục bộ" in parent.request(editor)[2]
              and sql(f"SELECT TOP 1 Source FROM dbo.AiUsageLogs WHERE ParentId=N'{parent_id}' ORDER BY Id DESC;") == "Offline",
              "PAI-21 with no key and no credit the offline helper answers, the AI is not called, credits never go negative")

        # ---------- buying a pack (simulated checkout) ----------
        orders = lambda: sql(f"SELECT COUNT(*) FROM dbo.AiCreditOrders WHERE ParentId=N'{parent_id}';")
        form(parent, "/ai-settings", "/ai-settings/buy", [("plan", "FREE999")])
        check(orders() == "0", "PAI-22 an unknown pack is refused")
        status, headers, _ = form(parent, "/ai-settings", "/ai-settings/buy", [("plan", "P20")])
        order = sql(f"SELECT Id FROM dbo.AiCreditOrders WHERE ParentId=N'{parent_id}';")
        check(status == 302 and headers.get("Location", "").endswith(f"/ai-settings/checkout/{order}")
              and sql(f"SELECT Status + N'|' + CAST(Credits AS nvarchar) + N'|' + CAST(AmountVnd AS nvarchar) FROM dbo.AiCreditOrders WHERE Id={order};") == "Pending|20|19000",
              "PAI-23 buying a pack creates a pending order with the server's price and opens the checkout")
        check("mô phỏng" in parent.request(f"/ai-settings/checkout/{order}")[2], "PAI-24 the checkout says it is simulated")
        check(other.request(f"/ai-settings/checkout/{order}")[0] == 404, "PAI-25 another parent cannot see the order")
        form(other, "/ai-settings", f"/ai-settings/checkout/{order}/pay")
        check(credits() == "0", "PAI-26 another parent cannot pay it for credits")
        form(parent, f"/ai-settings/checkout/{order}", f"/ai-settings/checkout/{order}/pay")
        check(credits() == "20" and sql(f"SELECT Status FROM dbo.AiCreditOrders WHERE Id={order};") == "Paid", "PAI-27 paying adds the pack's credits")
        form(parent, "/ai-settings", f"/ai-settings/checkout/{order}/pay")
        check(credits() == "20", "PAI-28 paying the same order twice adds nothing")
        check(sql(f"SELECT COUNT(*) FROM dbo.Notifications WHERE UserId=N'{parent_id}' AND LinkUrl=N'/ai-settings';") == "1", "PAI-29 the parent is notified of the credits")
        form(parent, "/ai-settings", "/ai-settings/buy", [("plan", "P100")])
        second = sql(f"SELECT Id FROM dbo.AiCreditOrders WHERE ParentId=N'{parent_id}' AND PlanCode=N'P100';")
        form(parent, f"/ai-settings/checkout/{second}", f"/ai-settings/checkout/{second}/cancel")
        form(parent, "/ai-settings", f"/ai-settings/checkout/{second}/pay")
        check(sql(f"SELECT Status FROM dbo.AiCreditOrders WHERE Id={second};") == "Cancelled" and credits() == "20", "PAI-30 a cancelled order cannot be paid")
        form(parent, editor, suggest, [("count", "1")])
        check(generated_with() == SYSTEM_KEY and credits() == "19", "PAI-31 bought credits are spent like free ones")

        # ---------- other parents and leaks ----------
        status = form(other, "/family-lessons", suggest, [("count", "1")])[0]
        check(status == 404, "PAI-32 another parent cannot ask the AI about this family's lesson")
    output = "\n".join(logs)
    check(PARENT_KEY not in output and SYSTEM_KEY not in output, "PAI-33 neither key appears in the app's logs")

    # ---------- a system without an AI key ----------
    with smoke.running_app(url, directory, {"Ai__ApiKey": "", "Ai__BaseUrl": fake_url}):
        parent = smoke.Client(url)
        parent.post_form("/login", {"Email": PARENT, "Password": PASSWORD})
        parent = smoke.Devices(parent)
        body = parent.request("/ai-settings")[2]
        check("tạm chưa bán gói lượt" in body, "PAI-34 without a system key packs are not sold")
        before = sql(f"SELECT COUNT(*) FROM dbo.AiCreditOrders WHERE ParentId=N'{parent_id}';")
        form(parent, "/ai-settings", "/ai-settings/buy", [("plan", "P20")])
        check(sql(f"SELECT COUNT(*) FROM dbo.AiCreditOrders WHERE ParentId=N'{parent_id}';") == before, "PAI-35 ... and buying is refused on the server")
        calls.clear()
        form(parent, editor, suggest, [("count", "1")])
        check(not calls and credits() == "19", "PAI-36 without a system key and without an own key the offline helper answers and credits are kept")
        form(parent, "/ai-settings", "/ai-settings/key", [("key", PARENT_KEY)])
        form(parent, editor, suggest, [("count", "1")])
        check(generated_with() == PARENT_KEY, "PAI-37 an own key still works when the system has no key")


def main():
    server = ThreadingHTTPServer(("127.0.0.1", 0), Fake)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    fake_url = f"http://127.0.0.1:{server.server_address[1]}"
    try:
        with tempfile.TemporaryDirectory(prefix="safelearn-private-mail-") as temporary:
            checks(family.free_url(), Path(temporary), fake_url)
    finally:
        server.shutdown()
        emails = f"N'{PARENT}', N'{OTHER}'"
        ids = f"SELECT Id FROM dbo.Users WHERE Email IN ({emails})"
        lessons = f"SELECT Id FROM dbo.Lessons WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}')"
        quizzes = f"SELECT Id FROM dbo.Quizzes WHERE LessonId IN ({lessons})"
        for statement in (
                f"DELETE FROM dbo.AiUsageLogs WHERE ParentId IN ({ids});", f"DELETE FROM dbo.AiCreditOrders WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.ParentAiAccounts WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.QuizQuestions WHERE QuizId IN ({quizzes});", f"DELETE FROM dbo.Quizzes WHERE Id IN ({quizzes});",
                f"DELETE FROM dbo.QuestionOptions WHERE QuestionId IN (SELECT Id FROM dbo.Questions WHERE LessonId IN ({lessons}));",
                f"DELETE FROM dbo.Questions WHERE LessonId IN ({lessons});",
                *[f"DELETE FROM dbo.{table} WHERE LessonId IN ({lessons});" for table in ("LessonActivities", "LessonContents")],
                f"DELETE FROM dbo.Lessons WHERE Id IN ({lessons});",
                f"DELETE FROM dbo.Notifications WHERE UserId IN ({ids});",
                *[f"DELETE FROM dbo.{table} WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids}));"
                  for table in ("DailyUsages", "LearningSessions", "Streaks", "SubjectProgresses")],
                f"DELETE FROM dbo.UserConsents WHERE ChildProfileId IN (SELECT Id FROM dbo.ChildProfiles WHERE ParentId IN ({ids})); DELETE FROM dbo.ChildProfiles WHERE ParentId IN ({ids});",
                f"DELETE FROM dbo.SubjectGrades WHERE SubjectId IN (SELECT Id FROM dbo.Subjects WHERE Code=N'{CODE}');", f"DELETE FROM dbo.Subjects WHERE Code=N'{CODE}';",
                f"DELETE FROM dbo.AuditLogs WHERE ActorId IN ({ids}) OR EntityId IN ({ids});", f"DELETE FROM dbo.LoginHistories WHERE UserNameTried IN ({emails});",
                f"DELETE FROM dbo.Users WHERE Email IN ({emails});"):
            sql(statement)
        check(sql(f"SELECT COUNT(*) FROM dbo.Users WHERE Email IN ({emails});") == "0" and sql(f"SELECT COUNT(*) FROM dbo.Subjects WHERE Code=N'{CODE}';") == "0",
              "generated parent AI data is cleaned up")
    print(f"RESULT {smoke.checks}/{smoke.checks} passed (parent AI: own key + credits + packs)")


if __name__ == "__main__":
    main()
