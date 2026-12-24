"""Studio 存储层离线测试：加密落盘、隔离、会话/轮次/计划、导出与整理本。

全部测试使用临时目录与本地 DPAPI，不联网、不调用真实模型。
"""
from __future__ import annotations

import base64
import json
import shutil
import sqlite3
import tempfile
import threading
import unittest
from pathlib import Path
from typing import Any

from backend.studio import (
    DUPLICATE_NOTE_MESSAGE,
    DUPLICATE_TAG_MESSAGE,
    TARGET_CONFLICT_MESSAGE,
    TURN_FINISHED_MESSAGE,
    StudioStore,
)
from backend.studio_core import (
    FORBIDDEN_NOTEBOOK_MESSAGE,
    INTERRUPTED_MESSAGE,
    UNREADABLE_MESSAGE,
    VALIDATION_MESSAGE,
    StudioConflict,
    StudioForbidden,
    StudioInvalid,
    StudioNotFound,
    StudioUnavailable,
    clean_studio_answer,
    scan_hidden_protocols,
    validate_subagent,
)

STUDENT_SALT = b'store-test-student-salt-0001'
TEACHER_SALT = b'store-test-teacher-salt-0001'
PNG_BYTES = b'\x89PNG\r\n\x1a\n' + b'STUDIO-IMAGE-SECRET-PAYLOAD-0123456789' * 3


def make_store(root: Path, role: str = 'student', *, username: str | None = None,
               salt: bytes | None = None) -> StudioStore:
    if username is None:
        username = 'student' if role == 'student' else 'teacher'
    if salt is None:
        salt = STUDENT_SALT if role == 'student' else TEACHER_SALT
    return StudioStore(root, username=username, salt=salt, role=role)


def start_turn(store: StudioStore, sid: str, action: str, prompt: str, **extra: Any) -> str:
    raw: dict[str, Any] = {'action': action, 'prompt': prompt}
    raw.update(extra)
    return store.start_turn(sid, raw)['turn']['id']


def finish_turn(store: StudioStore, sid: str, tid: str, answer: str, *, suggestion: str | None = None,
                meta: dict[str, Any] | None = None) -> dict[str, Any]:
    store.claim_generation(sid, tid)
    return store.complete_turn(tid, answer=answer, suggestion=suggestion, meta=meta)['turn']


def turn_roundtrip(store: StudioStore, sid: str, action: str, prompt: str, answer: str, **extra: Any) -> str:
    tid = start_turn(store, sid, action, prompt, **extra)
    finish_turn(store, sid, tid, answer, suggestion=extra.get('suggestion'), meta=extra.get('meta'))
    return tid


def upload_png(store: StudioStore, name: str = 'note.png', raw: bytes = PNG_BYTES) -> dict[str, Any]:
    return store.upload_asset({'name': name, 'mime': 'image/png', 'data': base64.b64encode(raw).decode('ascii')})


class StudioBase(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = Path(tempfile.mkdtemp(prefix='finedu-studio-store-'))
        self.root = self.tmp / 'data'
        self.root.mkdir(parents=True, exist_ok=True)
        self.student = make_store(self.root)
        self.teacher = make_store(self.root, 'teacher')

    def tearDown(self) -> None:
        shutil.rmtree(self.tmp, ignore_errors=True)


class StudioSecurityTests(StudioBase):
    def test_independent_database_and_encrypted_at_rest(self) -> None:
        learning = self.root / 'learning.sqlite3'
        learning.write_bytes(b'LEARNING-SENTINEL-DO-NOT-TOUCH')
        account = self.root / 'account.sqlite3'
        account.write_bytes(b'ACCOUNT-SENTINEL')
        db_before = sorted(str(p.relative_to(self.root)) for p in self.root.rglob('*') if p.is_file())
        self.assertEqual(db_before, ['account.sqlite3', 'learning.sqlite3'])

        sid = self.student.create_session({})['session']['id']
        title = '机密标题：二次函数配方'
        self.student.patch_session(sid, {'title': title})
        tid = start_turn(self.student, sid, 'coach', '学生私密问题：如何把一般式配方？',
                         quote='私密引用文本', context=[{'kind': 'profile', 'label': '档案标签甲',
                                                       'excerpt': '档案摘录内容：配方法薄弱'}])
        finish_turn(self.student, sid, tid, '保密的答案正文：先提二次项系数。',
                    suggestion='要不要再练一道配方题？', meta={'subject': '数学', 'topic': '二次函数配方'})

        tag = self.student.create_tag({'name': '我的易错点'})['tag']
        asset = upload_png(self.student, name='秘密图片名称.png')
        blocks = [
            {'type': 'text', 'text': '绝密笔记正文：顶点坐标公式'},
            {'type': 'quote', 'text': '引文内容甲乙丙'},
            {'type': 'image', 'assetId': asset['assetId'], 'name': '秘密图片名称.png', 'alt': '配图说明丁'},
        ]
        entry = self.student.create_entry({'blocks': blocks, 'note': '私密备注：晚上复习',
                                           'subject': '数学', 'topic': '顶点式', 'tags': [tag['id']]})
        self.assertFalse(entry['duplicate'])

        # 独立目录、独立数据库、独立资产文件；不触碰 learning.sqlite3 / account.sqlite3。
        self.assertTrue((self.root / 'studio' / 'student' / 'sessions.sqlite3').is_file())
        self.assertTrue((self.root / 'studio' / 'student' / 'notebook.sqlite3').is_file())
        self.assertFalse((self.root / 'studio' / 'teacher').exists())
        self.assertFalse((self.root / 'studio' / 'student' / 'sessions.sqlite3').samefile(learning))
        self.assertEqual(learning.read_bytes(), b'LEARNING-SENTINEL-DO-NOT-TOUCH')
        self.assertEqual(account.read_bytes(), b'ACCOUNT-SENTINEL')

        needles = [
            title, '学生私密问题', '私密引用文本', '档案摘录内容', '保密的答案正文', '要不要再练一道配方题',
            '二次函数配方', '我的易错点', '绝密笔记正文', '引文内容甲乙丙', '秘密图片名称', '配图说明丁',
            '私密备注', '顶点坐标公式', 'STUDIO-IMAGE-SECRET-PAYLOAD', 'FINEDU_STUDIO_META',
            'FINEDU_SUGGESTION', '档案标签甲',
        ]
        files = [p for p in (self.root / 'studio').rglob('*') if p.is_file()]
        self.assertGreaterEqual(len(files), 3, [str(p) for p in files])
        checked_wal = 0
        for path in files:
            blob = path.read_bytes()
            if path.name.endswith('-wal'):
                checked_wal += 1
            for needle in needles:
                for encoding in ('utf-8', 'utf-16-le', 'utf-16-be'):
                    encoded = needle.encode(encoding)
                    self.assertNotIn(encoded, blob, f'{needle!r} leaked in {path.name} ({encoding})')
        # 扫描覆盖 WAL（若存在）与独立 DPAPI 资产文件。
        self.assertTrue(any(p.suffix == '.dpapi' for p in files))
        self.assertEqual(checked_wal, sum(1 for p in files if p.name.endswith('-wal')))

        # 数据仍可正常取回：标题、正文、建议、识别、整理本、图片。
        session = self.student.get_session(sid)['session']
        self.assertEqual(session['title'], title)
        self.assertEqual((session['subject'], session['topic']), ('数学', '二次函数配方'))
        turn = self.student.get_turn(tid)['turn']
        self.assertEqual(turn['assistantMessage']['content'], '保密的答案正文：先提二次项系数。')
        self.assertEqual(turn['assistantMessage']['suggestion'], '要不要再练一道配方题？')
        self.assertEqual(turn['userMessage']['quote'], '私密引用文本')
        got_entry = self.student.get_entry(entry['entry']['id'])['entry']
        self.assertEqual(got_entry['plainText'], '绝密笔记正文：顶点坐标公式\n\n引文内容甲乙丙\n\n配图说明丁')
        asset_got = self.student.get_asset(asset['assetId'])
        self.assertEqual(base64.b64decode(asset_got['data']), PNG_BYTES)
        self.assertEqual(asset_got['data'], base64.b64encode(PNG_BYTES).decode('ascii'))

    def test_role_salt_and_account_isolation(self) -> None:
        sid = self.student.create_session({})['session']['id']
        self.student.patch_session(sid, {'title': '学生私有会话标题'})
        tid = start_turn(self.student, sid, 'coach', '学生私有提问')
        finish_turn(self.student, sid, tid, '学生私有回答')
        entry = self.student.create_entry({'blocks': [{'type': 'text', 'text': '学生私有笔记'}]})['entry']

        # 教师看不到学生的会话、轮次与整理本数据。
        with self.assertRaises(StudioNotFound) as ctx:
            self.teacher.get_session(sid)
        self.assertEqual(ctx.exception.message, '内容不存在或已删除。')
        with self.assertRaises(StudioNotFound):
            self.teacher.get_turn(tid)
        self.assertEqual(self.teacher.list_sessions()['total'], 0)
        # 教师访问整理本一律 403（同一安全文案），同角色数据也一律拒绝。
        with self.assertRaises(StudioForbidden):
            self.teacher.get_entry(entry['id'])

        # 教师访问整理本一律 403（同一安全文案）。
        notebook_calls = [
            lambda: self.teacher.list_tags(),
            lambda: self.teacher.create_tag({'name': '新标签'}),
            lambda: self.teacher.list_entries(),
            lambda: self.teacher.create_entry({'blocks': [{'type': 'text', 'text': 'x'}]}),
            lambda: self.teacher.get_entry(entry['id']),
            lambda: self.teacher.notebook_meta(),
            lambda: self.teacher.upload_asset({'name': 'a.png', 'mime': 'image/png', 'data': 'aGVsbG8='}),
            lambda: self.teacher.rename_tag('x', {'name': 'y'}),
            lambda: self.teacher.delete_tag('x'),
            lambda: self.teacher.delete_entry('x'),
        ]
        for call in notebook_calls:
            with self.assertRaises(StudioForbidden) as ctx:
                call()
            self.assertEqual(ctx.exception.message, FORBIDDEN_NOTEBOOK_MESSAGE)
            self.assertEqual(ctx.exception.status, 403)

        # 同角色、不同账户：即使共用根目录与盐，entropy 绑定 username，读不出别人的数据。
        intruder = StudioStore(self.root, username='student-other', salt=STUDENT_SALT, role='student')
        with self.assertRaises(StudioUnavailable) as ctx:
            intruder.list_sessions()
        self.assertEqual(ctx.exception.message, UNREADABLE_MESSAGE)
        self.assertNotIn('DPAPI', ctx.exception.message)
        self.assertNotIn('sqlite', ctx.exception.message.lower())

        # 另一个账户/profile 的独立数据根完全看不到原账户数据；新建数据互不串库。
        other_root = self.tmp / 'profile-other'
        other = StudioStore(other_root, username='student', salt=b'another-profile-salt', role='student')
        self.assertEqual(other.list_sessions()['total'], 0)
        with self.assertRaises(StudioNotFound):
            other.get_session(sid)
        other_sid = other.create_session({})['session']['id']
        self.assertNotEqual(other_sid, sid)
        other_entry = other.create_entry({'blocks': [{'type': 'text', 'text': '另一账户笔记'}]})['entry']
        self.assertEqual(other.list_entries()['total'], 1)
        self.assertEqual(self.student.list_entries()['total'], 1)
        self.assertEqual(self.student.list_entries()['items'][0]['id'], entry['id'])
        self.assertNotEqual(other_entry['id'], entry['id'])

        # 错误盐值无法解出已有数据（安全报错，不泄露密文/内部异常）。
        wrong_salt = StudioStore(self.root, username='student', salt=b'wrong-salt-0000', role='student')
        with self.assertRaises(StudioUnavailable) as ctx:
            wrong_salt.list_sessions()
        self.assertEqual(ctx.exception.message, UNREADABLE_MESSAGE)

        # entropy 绑定 role：把学生会话库原样放进教师目录，教师角色同样解不开。
        teacher_dir = self.root / 'studio' / 'teacher'
        teacher_dir.mkdir(parents=True, exist_ok=True)
        src = sqlite3.connect(str(self.root / 'studio' / 'student' / 'sessions.sqlite3'))
        dst = sqlite3.connect(str(teacher_dir / 'sessions.sqlite3'))
        try:
            src.backup(dst)
        finally:
            dst.close()
            src.close()
        role_swapped = StudioStore(self.root, username='student', salt=STUDENT_SALT, role='teacher')
        with self.assertRaises(StudioUnavailable) as ctx:
            role_swapped.list_sessions()
        self.assertEqual(ctx.exception.message, UNREADABLE_MESSAGE)
        # 学生库本身未受影响。
        self.assertEqual(self.student.list_sessions()['total'], 1)

    def test_wrong_salt_cannot_read_notebook_and_teacher_db_is_separate(self) -> None:
        tag = self.student.create_tag({'name': '学生私密标签'})['tag']
        self.student.create_entry({'blocks': [{'type': 'text', 'text': '学生私密条目'}], 'tags': [tag['id']]})
        wrong = StudioStore(self.root, username='student', salt=b'bad-salt', role='student')
        with self.assertRaises(StudioUnavailable) as ctx:
            wrong.list_entries()
        self.assertEqual(ctx.exception.message, UNREADABLE_MESSAGE)
        self.assertFalse((self.root / 'studio' / 'teacher' / 'notebook.sqlite3').exists())
        # 教师独立库不受学生库影响，且不会创建教师整理本库。
        tsid = self.teacher.create_session({})['session']['id']
        self.teacher.patch_session(tsid, {'title': '教师会话'})
        self.assertFalse((self.root / 'studio' / 'teacher' / 'notebook.sqlite3').exists())
        self.assertEqual(self.student.list_entries()['total'], 1)

    def test_corrupt_database_and_ciphertext_report_safe_errors(self) -> None:
        # 1) 整个 DB 文件损坏：安全 503，不泄露 sqlite 内部信息。
        root_db = self.tmp / 'corrupt-db'
        store = make_store(root_db)
        store.create_session({})
        db = root_db / 'studio' / 'student' / 'sessions.sqlite3'
        for extra in ('-wal', '-shm'):
            p = Path(str(db) + extra)
            if p.exists():
                p.unlink()
        db.write_bytes(b'this is not a sqlite database' * 64)
        broken = make_store(root_db)
        with self.assertRaises(StudioUnavailable) as ctx:
            broken.list_sessions()
        self.assertIn(ctx.exception.message, (UNREADABLE_MESSAGE, '本地数据加密组件不可用，无法读取或保存学习数据。'))
        self.assertNotIn('sqlite', ctx.exception.message.lower())
        self.assertNotIn('database', ctx.exception.message.lower())
        self.assertNotIn('file is not', ctx.exception.message.lower())

        # 2) 整理本 DB 损坏：同样安全报错。
        root_nb = self.tmp / 'corrupt-nb'
        store_nb = make_store(root_nb)
        store_nb.create_tag({'name': '标签'})
        nb = root_nb / 'studio' / 'student' / 'notebook.sqlite3'
        for extra in ('-wal', '-shm'):
            p = Path(str(nb) + extra)
            if p.exists():
                p.unlink()
        nb.write_bytes(b'\x00\x01\x02 broken notebook' * 40)
        broken_nb = make_store(root_nb)
        with self.assertRaises(StudioUnavailable) as ctx:
            broken_nb.list_tags()
        self.assertNotIn('sqlite', ctx.exception.message.lower())

        # 3) 密文被篡改：列表/读取安全报错，不返回乱码。
        root_ct = self.tmp / 'corrupt-cipher'
        store_ct = make_store(root_ct)
        sid = store_ct.create_session({})['session']['id']
        store_ct.patch_session(sid, {'title': '会被篡改的标题'})
        tid = turn_roundtrip(store_ct, sid, 'coach', '正常问题', '正常回答')
        db_path = root_ct / 'studio' / 'student' / 'sessions.sqlite3'
        conn = sqlite3.connect(str(db_path))
        try:
            conn.execute("UPDATE messages SET content=? WHERE role='assistant' AND turn_id=?", (b'garbage-ciphertext', tid))
            conn.commit()
        finally:
            conn.close()
        with self.assertRaises(StudioUnavailable) as ctx:
            store_ct.get_turn(tid)
        self.assertEqual(ctx.exception.message, UNREADABLE_MESSAGE)

        # 4) 资产密文损坏：安全报错。
        asset = upload_png(store_ct)
        asset_path = root_ct / 'studio' / 'student' / 'assets' / f"{asset['assetId']}.dpapi"
        asset_path.write_bytes(b'not-a-dpapi-blob')
        with self.assertRaises(StudioUnavailable) as ctx:
            store_ct.get_asset(asset['assetId'])
        self.assertIn(ctx.exception.message, (UNREADABLE_MESSAGE, '本地数据加密组件不可用，无法读取或保存学习数据。'))


class StudioSessionTests(StudioBase):
    def test_defaults_title_auto_naming_once_and_manual_title(self) -> None:
        # 新建空会话：默认回退值。
        created = self.student.create_session({})['session']
        sid = created['id']
        self.assertEqual(created['title'], '综合 · 未分类')
        self.assertEqual(created['subject'], '综合')
        self.assertEqual(created['stage'], '')
        self.assertEqual(created['topic'], '未分类')
        self.assertEqual(created['kind'], 'student')
        self.assertEqual(created['turnCount'], 0)
        self.assertEqual(created['messageCount'], 0)
        self.assertIsNone(created['lastAction'])

        # 首轮识别：自动命名一次，并更新学科/主科目。
        t1 = turn_roundtrip(self.student, sid, 'coach', '一元二次方程怎么解？',
                            '先因式分解，再配方。', meta={'subject': '数学', 'topic': '一元二次方程'})
        s = self.student.get_session(sid)['session']
        self.assertEqual(s['title'], '数学 · 一元二次方程')
        self.assertEqual((s['subject'], s['topic']), ('数学', '一元二次方程'))
        self.assertEqual(s['turnCount'], 1)
        self.assertEqual(s['messageCount'], 2)
        self.assertEqual(s['lastAction'], 'coach')
        self.assertEqual(s['lastActionLabel'], '学习教练')

        # 第二轮识别：标题不再自动改名，但主科目/主题仍跟随识别更新（跨科目）。
        t2 = turn_roundtrip(self.student, sid, 'practice', '来两道物理题', '第一题……',
                            meta={'subject': '物理', 'topic': '牛顿第二定律'})
        s = self.student.get_session(sid)['session']
        self.assertEqual(s['title'], '数学 · 一元二次方程')
        self.assertEqual((s['subject'], s['topic']), ('物理', '牛顿第二定律'))
        self.assertEqual(s['turnCount'], 2)
        self.assertEqual(s['lastAction'], 'practice')
        # 自动识别只更新存储字段，不修改历史回答正文。
        turn = self.student.get_turn(t1)['turn']
        self.assertEqual(turn['assistantMessage']['content'], '先因式分解，再配方。')
        self.assertEqual(self.student.get_turn(t2)['turn']['action'], 'practice')

        # 手改标题后，后续识别不得覆盖手改标题；手改字段优先于识别。
        patched = self.student.patch_session(sid, {'title': '我的专属标题'})['session']
        self.assertEqual(patched['title'], '我的专属标题')
        turn_roundtrip(self.student, sid, 'coach', '第三轮', '第三轮回答',
                       meta={'subject': '化学', 'topic': '氧化还原'})
        s = self.student.get_session(sid)['session']
        self.assertEqual(s['title'], '我的专属标题')
        self.assertEqual((s['subject'], s['topic']), ('化学', '氧化还原'))

        # 手改 topic/subject 后，识别不再覆盖该字段。
        self.student.patch_session(sid, {'topic': '手改主题'})
        turn_roundtrip(self.student, sid, 'coach', '第四轮', '第四轮回答',
                       meta={'subject': '生物', 'topic': '细胞分裂'})
        s = self.student.get_session(sid)['session']
        self.assertEqual(s['subject'], '生物')
        self.assertEqual(s['topic'], '手改主题')
        self.assertEqual(s['title'], '我的专属标题')

        # 新建时直接带有标题/字段：保留手填值，首次识别不覆盖手填字段。
        s2 = self.student.create_session({'title': '直接手填标题', 'subject': '英语', 'topic': '时态'})['session']
        self.assertEqual((s2['title'], s2['subject'], s2['topic']), ('直接手填标题', '英语', '时态'))
        turn_roundtrip(self.student, s2['id'], 'coach', '时态问题', '时态回答',
                       meta={'subject': '数学', 'topic': '函数'})
        s2 = self.student.get_session(s2['id'])['session']
        self.assertEqual((s2['title'], s2['subject'], s2['topic']), ('直接手填标题', '英语', '时态'))

        # 未识别（meta 为空/非法）时回退默认值；自动命名仍只发生一次。
        s3 = self.student.create_session({})['session']
        turn_roundtrip(self.student, s3['id'], 'coach', '没有识别信息的问题', '没有识别信息的回答')
        s3_after = self.student.get_session(s3['id'])['session']
        self.assertEqual(s3_after['title'], '综合 · 未分类')
        self.assertEqual((s3_after['subject'], s3_after['topic']), ('综合', '未分类'))
        turn_roundtrip(self.student, s3['id'], 'coach', '第二轮仍无识别', '第二轮回答',
                       meta={'subject': '数学', 'topic': '方程'})
        s3_after = self.student.get_session(s3['id'])['session']
        self.assertEqual(s3_after['title'], '综合 · 未分类')
        self.assertEqual((s3_after['subject'], s3_after['topic']), ('数学', '方程'))

        # 只手动改学科（未手动改标题）：在尚未自动命名时生成组合标题，之后不再自动改；
        # 手动设置的 subject 不再被识别覆盖，未手改的 topic 仍可被识别更新。
        s4 = self.student.create_session({})['session']
        p = self.student.patch_session(s4['id'], {'subject': '地理'})['session']
        self.assertEqual(p['title'], '地理 · 未分类')
        turn_roundtrip(self.student, s4['id'], 'coach', '地理问题', '地理回答',
                       meta={'subject': '历史', 'topic': '工业革命'})
        s4_after = self.student.get_session(s4['id'])['session']
        self.assertEqual(s4_after['title'], '地理 · 未分类')
        self.assertEqual((s4_after['subject'], s4_after['topic']), ('地理', '工业革命'))

        # 学生忽略 stage 字段；不存在的会话报 404；非法字段报 422。
        self.assertEqual(self.student.create_session({'stage': '高中'})['session']['stage'], '')
        with self.assertRaises(StudioNotFound):
            self.student.get_session('no-such-session')
        with self.assertRaises(StudioInvalid):
            self.student.patch_session(sid, {'title': '   '})
        with self.assertRaises(StudioInvalid):
            self.student.create_session({'subject': 123})

    def test_teacher_title_defaults_and_first_recognition_only(self) -> None:
        created = self.teacher.create_session({})['session']
        sid = created['id']
        self.assertEqual(created['title'], '未分类 · 未设置 · 未命名课题')
        self.assertEqual((created['subject'], created['stage'], created['topic']), ('未分类', '未设置', '未命名课题'))
        self.assertEqual(created['kind'], 'teacher')
        t1 = turn_roundtrip(self.teacher, sid, 'discussion', '怎样讲分数？', '可以从分披萨引入。',
                            meta={'subject': '数学', 'stage': '小学三年级', 'topic': '分数初步认识'})
        s = self.teacher.get_session(sid)['session']
        self.assertEqual(s['title'], '数学 · 小学三年级 · 分数初步认识')
        # 第二轮：首次识别只发生一次，教师主题/学段不随后的讨论自动变化。
        turn_roundtrip(self.teacher, sid, 'discussion', '继续讨论', '继续回答',
                       meta={'subject': '语文', 'stage': '高中', 'topic': '文言文'})
        s = self.teacher.get_session(sid)['session']
        self.assertEqual(s['title'], '数学 · 小学三年级 · 分数初步认识')
        self.assertEqual((s['subject'], s['stage'], s['topic']), ('数学', '小学三年级', '分数初步认识'))
        self.assertIn('讨论', self.teacher.get_turn(t1)['turn']['actionLabel'])

        # 手改后不被任何自动识别覆盖。
        self.teacher.patch_session(sid, {'topic': '手改课题'})
        s = self.teacher.get_session(sid)['session']
        self.assertEqual(s['topic'], '手改课题')
        self.assertEqual(s['title'], '数学 · 小学三年级 · 分数初步认识')

    def test_three_student_actions_share_session_and_suggestions_cleared(self) -> None:
        sid = self.student.create_session({})['session']['id']
        t1 = turn_roundtrip(self.student, sid, 'coach', '教练问题', '教练回答',
                            suggestion='要不要我总结一下方法？', meta={'subject': '数学', 'topic': '一元二次方程'})
        t2 = turn_roundtrip(self.student, sid, 'practice', '出两道练习题', '练习题正文', suggestion='做完后给我看看。')
        t3 = turn_roundtrip(self.student, sid, 'review', '批改我的作业', '批改结果正文', suggestion='需要我讲解错题吗？')
        # 三个动作同一会话。
        s = self.student.get_session(sid)['session']
        self.assertEqual(s['turnCount'], 3)
        self.assertEqual(s['messageCount'], 6)
        self.assertEqual(s['lastAction'], 'review')
        self.assertEqual(s['lastActionLabel'], '作业点评')
        details = self.student.session_turns(sid, 1, 50)
        self.assertEqual([t['action'] for t in details['items']], ['coach', 'practice', 'review'])
        self.assertEqual(details['total'], 3)
        # 只有最新一轮保留建议；旧建议在开始新轮次时被清除（含数据库层面，不仅视图隐藏）。
        for old in (t1, t2):
            self.assertNotIn('suggestion', self.student.get_turn(old)['turn']['assistantMessage'])
        self.assertEqual(self.student.get_turn(t3)['turn']['assistantMessage']['suggestion'], '需要我讲解错题吗？')
        conn = sqlite3.connect(str(self.root / 'studio' / 'student' / 'sessions.sqlite3'))
        try:
            rows = conn.execute("SELECT suggestion FROM messages WHERE session_id=? AND role='assistant'", (sid,)).fetchall()
        finally:
            conn.close()
        non_null = [r[0] for r in rows if r[0] is not None]
        self.assertEqual(len(non_null), 1)
        # 再开一轮（尚未完成）：仅剩的建议也被清除。
        t4 = start_turn(self.student, sid, 'coach', '新一轮尚未完成')
        self.assertNotIn('suggestion', self.student.get_turn(t3)['turn']['assistantMessage'])
        self.assertIsNone(self.student.get_turn(t4)['turn']['assistantMessage'])
        # 教师同样保留一条智能输入建议。
        tsid = self.teacher.create_session({})['session']['id']
        tt = turn_roundtrip(self.teacher, tsid, 'discussion', '讨论', '教师回答', suggestion='要不要把课堂活动再细化一下？')
        assistant = self.teacher.get_turn(tt)['turn']['assistantMessage']
        self.assertEqual(assistant.get('suggestion'), '要不要把课堂活动再细化一下？')

    def test_student_action_rules_and_teacher_four_actions(self) -> None:
        sid = self.student.create_session({})['session']['id']
        for bad_action in ('design', 'exercise', 'feedback', 'discussion', 'unknown', ''):
            with self.assertRaises(StudioInvalid):
                start_turn(self.student, sid, bad_action, '问题')
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'coach', '   ')
        with self.assertRaises(StudioInvalid):
            self.student.start_turn(sid, {'action': 'coach', 'prompt': 'x', 'followUp': 'yes'})

        tsid = self.teacher.create_session({})['session']['id']
        for bad_action in ('coach', 'practice', 'review'):
            with self.assertRaises(StudioInvalid):
                start_turn(self.teacher, tsid, bad_action, '问题')
        # 教师四入口：design / exercise / feedback 为一次性任务，discussion 为多轮对话。
        for action, label in (('design', '备课设计'), ('exercise', '练习生成'), ('feedback', '作业点评'), ('discussion', '备课讨论')):
            tid = turn_roundtrip(self.teacher, tsid, action, f'{label}的请求', f'{label}的回答')
            turn = self.teacher.get_turn(tid)['turn']
            self.assertEqual(turn['action'], action)
            self.assertEqual(turn['actionLabel'], label)
            self.assertTrue(turn['assistantMessage'])

    def test_follow_up_target_resolution_and_conflict(self) -> None:
        # 教师一次性产出：多结果时必须明确目标结果，否则拒绝。
        sid = self.teacher.create_session({})['session']['id']
        d1 = turn_roundtrip(self.teacher, sid, 'design', '设计第一节课', '第一份教学目标与活动。')
        # 无已完成结果时追问：冲突。
        s0 = self.teacher.create_session({})['session']['id']
        with self.assertRaises(StudioConflict) as ctx:
            start_turn(self.teacher, s0, 'design', '追问但无结果', followUp=True)
        self.assertIn('没有可追问的结果', ctx.exception.message)
        # 单个结果时自动指向它。
        f1 = start_turn(self.teacher, sid, 'design', '把活动再具体一点', followUp=True)
        turn_f1 = self.teacher.get_turn(f1)['turn']
        self.assertTrue(turn_f1['isFollowUp'])
        self.assertEqual(turn_f1['targetTurnId'], d1)
        plan = self.teacher.plan_generation(sid, f1)
        self.assertEqual(plan['history'][0]['role'], 'user')
        self.assertIn('追问目标结果', plan['history'][0]['content'])
        self.assertEqual(plan['history'][1]['role'], 'assistant')
        self.assertIn('第一份教学目标与活动', plan['history'][1]['content'])
        self.assertIn('追问目标结果', plan['history'][1]['content'])
        self.assertIn('设计', plan['history'][1]['content'])
        finish_turn(self.teacher, sid, f1, '追问后的补充活动。')

        # 第二轮独立一次性产出：现在有两个结果，未指定对象必须拒绝。
        d2 = turn_roundtrip(self.teacher, sid, 'design', '再设计一节课', '第二份教学目标与活动。')
        with self.assertRaises(StudioConflict) as ctx:
            start_turn(self.teacher, sid, 'design', '不明确对象的追问', followUp=True)
        self.assertEqual(ctx.exception.message, TARGET_CONFLICT_MESSAGE)
        # 显式指定目标即可；且目标必须属于当前会话/已完成有正文。
        f2 = start_turn(self.teacher, sid, 'design', '针对第二份的追问', followUp=True, targetTurnId=d2)
        plan2 = self.teacher.plan_generation(sid, f2)
        self.assertIn('第二份教学目标与活动', plan2['history'][1]['content'])
        self.assertNotIn('第一份教学目标与活动', plan2['history'][1]['content'])
        # 指定不存在的目标 / 其他会话目标：拒绝。
        with self.assertRaises(StudioConflict):
            start_turn(self.teacher, sid, 'design', '追问不存在目标', followUp=True, targetTurnId='missing-turn')
        other_sid = self.teacher.create_session({})['session']['id']
        with self.assertRaises(StudioConflict):
            start_turn(self.teacher, other_sid, 'design', '追问别会话目标', followUp=True, targetTurnId=d2)
        # 未完成的目标不能追问。
        pending = start_turn(self.teacher, sid, 'exercise', '待完成练习')
        with self.assertRaises(StudioConflict):
            start_turn(self.teacher, sid, 'exercise', '追问未完成结果', followUp=True, targetTurnId=pending)
        # 完成该练习后，多个一次性结果并存，自动选择仍须拒绝；显式指定练习为目标即可追问。
        finish_turn(self.teacher, sid, pending, '练习题目与答案。')
        with self.assertRaises(StudioConflict) as ctx:
            start_turn(self.teacher, sid, 'exercise', '换一组更简单的题', followUp=True)
        self.assertEqual(ctx.exception.message, TARGET_CONFLICT_MESSAGE)
        f3 = start_turn(self.teacher, sid, 'exercise', '换一组更简单的题', followUp=True, targetTurnId=pending)
        self.assertEqual(self.teacher.get_turn(f3)['turn']['targetTurnId'], pending)
        # 不同一次性动作（design）的追问只匹配 design 目标（自动选择时不会选 exercise）。
        f4 = start_turn(self.teacher, sid, 'design', '设计追问', followUp=True, targetTurnId=d2)
        self.assertEqual(self.teacher.get_turn(f4)['turn']['targetTurnId'], d2)
        # 教师讨论为多轮：自动取最近一条讨论结果。
        ds1 = turn_roundtrip(self.teacher, sid, 'discussion', '讨论一', '讨论一回答')
        ds2 = turn_roundtrip(self.teacher, sid, 'discussion', '讨论二', '讨论二回答')
        f5 = start_turn(self.teacher, sid, 'discussion', '继续讨论', followUp=True)
        self.assertEqual(self.teacher.get_turn(f5)['turn']['targetTurnId'], ds2)

        # 学生教练：默认最近一条已完成的教练轮次；练习是一次性但学生不支持追问自动语义之外的目标。
        ssid = self.student.create_session({})['session']['id']
        c1 = turn_roundtrip(self.student, ssid, 'coach', '教练一', '教练一回答')
        c2 = turn_roundtrip(self.student, ssid, 'coach', '教练二', '教练二回答')
        cf = start_turn(self.student, ssid, 'coach', '继续教练', followUp=True)
        self.assertEqual(self.student.get_turn(cf)['turn']['targetTurnId'], c2)
        # 显式指定更早的教练轮次作为目标。
        cf2 = start_turn(self.student, ssid, 'coach', '回到第一轮', followUp=True, targetTurnId=c1)
        plan_cf2 = self.student.plan_generation(ssid, cf2)
        self.assertIn('教练一回答', plan_cf2['history'][1]['content'])
        # 学生的练习/点评为一次性任务：无显式目标时，追问自动指向同类上一结果。
        p1 = turn_roundtrip(self.student, ssid, 'practice', '出题', '题目答案')
        pf = start_turn(self.student, ssid, 'practice', '再出题', followUp=True)
        self.assertEqual(self.student.get_turn(pf)['turn']['targetTurnId'], p1)
        r1 = turn_roundtrip(self.student, ssid, 'review', '点评', '点评回答')
        rf = start_turn(self.student, ssid, 'review', '再点评', followUp=True)
        self.assertEqual(self.student.get_turn(rf)['turn']['targetTurnId'], r1)
        self.assertTrue(p1 and r1)

    def test_claim_conflict_fail_turn_and_restart_recovery(self) -> None:
        sid = self.student.create_session({})['session']['id']
        tid = start_turn(self.student, sid, 'coach', '准备生成的问题')
        self.assertEqual(self.student.get_turn(tid)['turn']['state'], 'queued')
        plan = self.student.claim_generation(sid, tid)
        self.assertEqual(plan['turnId'], tid)
        self.assertEqual(self.student.get_turn(tid)['turn']['state'], 'running')
        with self.assertRaises(StudioConflict) as ctx:
            self.student.claim_generation(sid, tid)
        self.assertEqual(ctx.exception.message, '该轮次正在生成，请勿重复提交。')
        # 跨会话不匹配的 claim 报 404。
        other_sid = self.student.create_session({})['session']['id']
        with self.assertRaises(StudioNotFound):
            self.student.claim_generation(other_sid, tid)

        # 模拟进程重启：仍处于 running 的轮次在下次打开时恢复为 failed（中断文案），且可重发。
        restarted = make_store(self.root)
        recovered = restarted.get_turn(tid)['turn']
        self.assertEqual(recovered['state'], 'failed')
        self.assertEqual(recovered['error'], INTERRUPTED_MESSAGE)
        self.assertIsNone(recovered['assistantMessage'])
        self.assertTrue(recovered['completedAt'])
        # 已失败的轮次不能再次 claim/complete。
        with self.assertRaises(StudioConflict) as ctx:
            restarted.claim_generation(sid, tid)
        self.assertEqual(ctx.exception.message, TURN_FINISHED_MESSAGE)
        with self.assertRaises(StudioConflict):
            restarted.complete_turn(tid, answer='不应写入')
        # 恢复后会话仍可继续，且旧建议为空。
        tid2 = turn_roundtrip(restarted, sid, 'coach', '重发的问题', '重发的回答', suggestion='重发后的建议')
        self.assertEqual(restarted.get_turn(tid2)['turn']['state'], 'completed')
        self.assertEqual(restarted.get_turn(tid2)['turn']['assistantMessage']['suggestion'], '重发后的建议')

        # queued 未认领也会被中断恢复。
        tid3 = start_turn(restarted, sid, 'practice', '排队后重启的问题')
        again = make_store(self.root)
        t3 = again.get_turn(tid3)['turn']
        self.assertEqual(t3['state'], 'failed')
        self.assertEqual(t3['error'], INTERRUPTED_MESSAGE)

        # fail_turn：仅 queued/running 可更新；之后幂等不覆盖；取消与失败文案。
        tid4 = start_turn(again, sid, 'coach', '用户取消的问题')
        cancelled = again.fail_turn(tid4, {'state': 'cancelled'})['turn']
        self.assertEqual(cancelled['state'], 'cancelled')
        self.assertEqual(cancelled['error'], '已取消生成。')
        # 已终态再 fail：保持原状态/错误不变。
        again.fail_turn(tid4, {'state': 'failed', 'error': '不应覆盖'})
        still = again.get_turn(tid4)['turn']
        self.assertEqual(still['state'], 'cancelled')
        self.assertEqual(still['error'], '已取消生成。')
        tid5 = start_turn(again, sid, 'coach', '无密钥失败的问题')
        failed = again.fail_turn(tid5, {'error': '请先配置 DeepSeek 密钥。'})['turn']
        self.assertEqual(failed['state'], 'failed')
        self.assertEqual(failed['error'], '请先配置 DeepSeek 密钥。')
        tid6 = start_turn(again, sid, 'coach', '默认失败的问题')
        default_failed = again.fail_turn(tid6, {})['turn']
        self.assertEqual(default_failed['state'], 'failed')
        self.assertEqual(default_failed['error'], '生成失败，请稍后重试。')
        with self.assertRaises(StudioInvalid):
            again.fail_turn(tid6, {'state': 'running'})
        with self.assertRaises(StudioInvalid):
            again.fail_turn(tid6, {'error': 'x' * 201})
        with self.assertRaises(StudioNotFound):
            again.fail_turn('missing-turn', {})

    def test_pagination_over_100_turns_and_sessions_no_duplicates_no_loss(self) -> None:
        sid = self.student.create_session({'title': '长会话'})['session']['id']
        turn_ids: list[str] = []
        for i in range(105):
            raw = {'action': 'coach', 'prompt': f'第{i:03d}个问题'}
            tid = self.student.start_turn(sid, raw)['turn']['id']
            self.student.claim_generation(sid, tid)
            self.student.complete_turn(tid, answer=f'第{i:03d}个回答', suggestion=f'建议{i:03d}')
            turn_ids.append(tid)
        # 旧建议已清除：仅最后一轮有建议，其余从未泄露到历史视图。
        self.assertEqual(self.student.get_turn(turn_ids[0])['turn']['assistantMessage'].get('suggestion'), None)
        self.assertEqual(self.student.get_turn(turn_ids[-2])['turn']['assistantMessage'].get('suggestion'), None)
        self.assertEqual(self.student.get_turn(turn_ids[-1])['turn']['assistantMessage']['suggestion'], '建议104')

        # 轮次分页：pageSize 上限 100；第 1 页 100 条，第 2 页 5 条，无重无漏。
        p1 = self.student.session_turns(sid, 1, 100)
        self.assertEqual((p1['total'], len(p1['items']), p1['hasMore']), (105, 100, True))
        p2 = self.student.session_turns(sid, 2, 100)
        self.assertEqual((p2['total'], len(p2['items']), p2['hasMore']), (105, 5, False))
        p3 = self.student.session_turns(sid, 3, 100)
        self.assertEqual((len(p3['items']), p3['hasMore']), (0, False))
        got_ids = [t['id'] for t in p1['items']] + [t['id'] for t in p2['items']]
        self.assertEqual(len(got_ids), 105)
        self.assertEqual(len(set(got_ids)), 105)
        self.assertEqual(set(got_ids), set(turn_ids))
        # page=1 为最新一页，页内按 ordinal 升序；第 2 页为最早的 5 条。
        self.assertEqual([t['ordinal'] for t in p1['items']][:3], [6, 7, 8])
        self.assertEqual(p1['items'][-1]['ordinal'], 105)
        self.assertEqual([t['ordinal'] for t in p2['items']], [1, 2, 3, 4, 5])
        # get_session 的最近轮次窗口不截断分页接口。
        detail = self.student.get_session(sid)
        self.assertEqual(detail['turnTotal'], 105)
        self.assertEqual(len(detail['turns']), 100)
        self.assertEqual(detail['turns'][-1]['id'], turn_ids[-1])

        # 会话分页 >100：新建 105 个（含已有 1 个），逐页无重无漏。
        for i in range(104):
            self.student.create_session({'title': f'批量会话{i:03d}'})
        ids: list[str] = []
        page = 1
        while True:
            res = self.student.list_sessions(page, 50)
            self.assertEqual(res['total'], 105)
            ids.extend(s['id'] for s in res['items'])
            if not res['hasMore']:
                break
            page += 1
        self.assertEqual(page, 3)
        self.assertEqual(len(ids), 105)
        self.assertEqual(len(set(ids)), 105)
        self.assertIn(sid, ids)
        # pageSize 超过上限/非法分页参数：422，不静默丢数据。
        for bad in ((1, 101), (0, 20), ('x', 20), (1, 'abc')):
            with self.assertRaises(StudioInvalid):
                self.student.list_sessions(bad[0], bad[1])
        with self.assertRaises(StudioInvalid):
            self.student.session_turns(sid, 1, 1000)
        # 会话搜索与标题字段。
        found = self.student.list_sessions(1, 20, '长会话')
        self.assertEqual([s['id'] for s in found['items']], [sid])
        self.assertEqual(self.student.list_sessions(1, 20, '不存在的查询')['total'], 0)

    def test_delete_session_clears_turns_messages_and_suggestions(self) -> None:
        sid = self.student.create_session({})['session']['id']
        t1 = turn_roundtrip(self.student, sid, 'coach', '要删除的问题', '要删除的回答', suggestion='要删除的建议')
        t2 = start_turn(self.student, sid, 'practice', '待处理问题')
        deleted = self.student.delete_session(sid)
        self.assertTrue(deleted['deleted'])
        self.assertEqual(deleted['id'], sid)
        for tid in (t1, t2):
            with self.assertRaises(StudioNotFound):
                self.student.get_turn(tid)
        with self.assertRaises(StudioNotFound):
            self.student.get_session(sid)
        with self.assertRaises(StudioNotFound):
            self.student.session_turns(sid)
        with self.assertRaises(StudioNotFound):
            self.student.delete_session(sid)
        with self.assertRaises(StudioNotFound):
            self.student.start_turn(sid, {'action': 'coach', 'prompt': 'x'})
        with self.assertRaises(StudioNotFound):
            self.student.export_session(sid)
        conn = sqlite3.connect(str(self.root / 'studio' / 'student' / 'sessions.sqlite3'))
        try:
            self.assertEqual(conn.execute('SELECT COUNT(*) FROM turns').fetchone()[0], 0)
            self.assertEqual(conn.execute('SELECT COUNT(*) FROM messages').fetchone()[0], 0)
            self.assertEqual(conn.execute('SELECT COUNT(*) FROM sessions').fetchone()[0], 0)
        finally:
            conn.close()
        # 长期手动删除所有会话后，列表/搜索均为空且新建仍正常。
        self.assertEqual(self.student.list_sessions()['total'], 0)
        self.assertEqual(self.student.list_sessions(1, 20, '要删除')['total'], 0)
        fresh = self.student.create_session({})['session']
        self.assertEqual(self.student.list_sessions()['total'], 1)
        self.assertNotEqual(fresh['id'], sid)


class StudioPlanTests(StudioBase):
    def test_student_coach_profile_boundary_and_practice_memory_boundary(self) -> None:
        sid = self.student.create_session({})['session']['id']
        coach = start_turn(
            self.student, sid, 'coach', '为什么函数图像开口向上？',
            quote='引用题干：求二次函数最小值',
            context=[{'kind': 'profile', 'label': '学习档案·函数', 'excerpt': '档案摘要：函数与图像薄弱'}],
        )
        plan = self.student.plan_generation(sid, coach)
        self.assertEqual(plan['role'], 'student')
        self.assertEqual(plan['action'], 'coach')
        self.assertEqual(plan['history'], [])
        system, prompt = plan['system'], plan['prompt']
        self.assertIn('学习教练', system)
        self.assertIn('FINEDU_STUDIO_META', system)
        self.assertIn('FINEDU_SUGGESTION', system)
        self.assertNotIn('学习记忆摘要', system)
        self.assertIn('来源：本轮学生提问', prompt)
        self.assertIn('为什么函数图像开口向上？', prompt)
        self.assertIn('引用题干：求二次函数最小值', prompt)
        self.assertIn('引用文本｜来源', prompt)
        self.assertIn('学习档案摘要', prompt)
        self.assertIn('学习档案·函数', prompt)
        self.assertIn('档案摘要：函数与图像薄弱', prompt)
        self.assertNotIn('学习记忆摘要', prompt)
        self.assertNotIn('整理本', prompt)
        self.assertNotIn('FINEDU_STUDIO_META', prompt)
        self.assertNotIn('FINEDU_SUGGESTION', prompt)
        self.assertNotIn('智能输入建议规则', prompt)
        self.assertNotIn('档案摘要：函数与图像薄弱', system)

        # 学生练习只允许 memory 摘要；coach 只允许 profile 摘要；review/教师不接受任何上下文。
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'coach', '错误摘要类型', context=[{'kind': 'memory', 'label': '记忆', 'excerpt': 'x'}])
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'practice', '错误摘要类型', context=[{'kind': 'profile', 'label': '档案', 'excerpt': 'x'}])
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'review', '点评不能带摘要', context=[{'kind': 'profile', 'label': '档案', 'excerpt': 'x'}])
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'practice', '未知来源类型', context=[{'kind': 'notebook', 'label': '整理本', 'excerpt': 'x'}])
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'practice', '空摘录', context=[{'kind': 'memory', 'label': '记忆', 'excerpt': '   '}])
        with self.assertRaises(StudioInvalid):
            start_turn(self.student, sid, 'practice', '超过 5 项', context=[{'kind': 'memory', 'label': f'记忆{i}', 'excerpt': 'x'} for i in range(6)])

        practice = start_turn(
            self.student, sid, 'practice', '根据薄弱点出两道题',
            context=[{'kind': 'memory', 'label': '学习记忆·配方法', 'excerpt': '记忆摘要：配方法步骤容易漏常数项'}],
        )
        plan_p = self.student.plan_generation(sid, practice)
        self.assertIn('练习生成', plan_p['system'])
        self.assertIn('学习记忆摘要', plan_p['prompt'])
        self.assertIn('学习记忆·配方法', plan_p['prompt'])
        self.assertIn('记忆摘要：配方法步骤容易漏常数项', plan_p['prompt'])
        self.assertNotIn('学习档案摘要', plan_p['prompt'])
        self.assertNotIn('档案摘要：函数与图像薄弱', plan_p['prompt'])
        self.assertNotIn('引用题干', plan_p['prompt'])
        # 练习是一次性任务：不带任何历史对话，也不注入整理本/旧建议。
        self.assertEqual(plan_p['history'], [])

        # 教师请求不携带任何学生上下文/档案/记忆/整理本。
        tsid = self.teacher.create_session({})['session']['id']
        with self.assertRaises(StudioInvalid):
            start_turn(self.teacher, tsid, 'design', '带摘要', context=[{'kind': 'profile', 'label': '档案', 'excerpt': 'x'}])
        td = start_turn(self.teacher, tsid, 'design', '设计一节函数课')
        plan_t = self.teacher.plan_generation(tsid, td)
        self.assertEqual(plan_t['actionLabel'], '备课设计')
        self.assertIn('教学设计', plan_t['system'])
        self.assertIn('FINEDU_STUDIO_META', plan_t['system'])
        # 教师同样获得智能输入建议协议（ghost text）。
        self.assertIn('FINEDU_SUGGESTION', plan_t['system'])
        self.assertIn('智能输入建议规则', plan_t['system'])
        self.assertNotIn('学习档案摘要', plan_t['system'])
        self.assertNotIn('学习记忆摘要', plan_t['system'])
        self.assertNotIn('学习档案摘要', plan_t['prompt'])
        self.assertNotIn('学习记忆摘要', plan_t['prompt'])
        self.assertNotIn('整理本', plan_t['system'] + plan_t['prompt'])
        self.assertEqual(plan_t['history'], [])

    def test_only_selected_excerpts_and_related_history_sent_not_full_data(self) -> None:
        sid = self.student.create_session({})['session']['id']
        # 先制造一轮教练对话（旧档案摘要 + 旧建议 + 旧回答），再制造一轮练习。
        old_coach = turn_roundtrip(
            self.student, sid, 'coach', '旧教练提问：函数单调性怎么判断？', '旧教练回答：看导数符号。',
            suggestion='旧教练建议：再做三道单调性题。', meta={'subject': '数学', 'topic': '函数单调性'},
            quote='旧引用：单调递增定义',
            context=[{'kind': 'profile', 'label': '旧档案标签', 'excerpt': '旧档案摘要：导数基础薄弱'}],
        )
        turn_roundtrip(
            self.student, sid, 'practice', '旧练习提问：求下列函数单调区间', '旧练习回答：第一题答案甲，第二题答案乙。',
            suggestion='旧练习建议：要不要看解析？',
            context=[{'kind': 'memory', 'label': '旧记忆标签', 'excerpt': '旧记忆摘要：区间端点书写易错'}],
        )
        # 新的教练轮：只带选中的一条新档案摘要；历史只包含先前教练轮（不含练习），且不含旧建议/旧档案摘要原文。
        new_coach = start_turn(
            self.student, sid, 'coach', '新教练提问：这道题为什么用判别式？',
            context=[{'kind': 'profile', 'label': '新选档案标签', 'excerpt': '新选档案摘要：判别式与根的关系需要巩固'}],
        )
        plan = self.student.plan_generation(sid, new_coach)
        prompt = plan['prompt']
        history_text = '\n'.join(m['content'] for m in plan['history'])
        everything = plan['system'] + '\n' + prompt + '\n' + history_text
        self.assertIn('新选档案摘要：判别式与根的关系需要巩固', prompt)
        self.assertIn('新选档案标签', prompt)
        # 未选择的其他摘要、整理本、旧建议、识别协议均可不上传。
        visible = prompt + '\n' + history_text
        for forbidden in ('FINEDU_STUDIO_META', 'FINEDU_SUGGESTION', 'FINEDU_MEMORY'):
            self.assertNotIn(forbidden, visible, forbidden)
        for forbidden in ('旧档案摘要', '旧记忆摘要', '旧档案标签', '旧记忆标签', '整理本', '旧教练建议', '旧练习建议',
                          '要不要看解析', '要不要再做三道'):
            self.assertNotIn(forbidden, everything, forbidden)
        # 相关历史含上一条教练问答及来源标注，不含练习内容、不含旧引用。
        self.assertIn('旧教练提问：函数单调性怎么判断？', history_text)
        self.assertIn('旧教练回答：看导数符号。', history_text)
        self.assertIn('相关历史｜来源：本会话第 1 轮「学习教练」', history_text)
        self.assertNotIn('旧练习回答', history_text)
        self.assertNotIn('旧练习提问', history_text)
        self.assertNotIn('旧引用：单调递增定义', everything)
        self.assertEqual([m['role'] for m in plan['history']], ['user', 'assistant'])
        # 当前问题只出现一次（在 prompt 中），且被标明来源。
        self.assertEqual(prompt.count('新教练提问：这道题为什么用判别式？'), 1)

        # 学生练习：只上传本轮主动选择的摘要，不带任何练习历史、教练历史、旧建议。
        practice2 = start_turn(
            self.student, sid, 'practice', '新练习提问：再出两道判别式题',
            context=[{'kind': 'memory', 'label': '新选记忆标签', 'excerpt': '新选记忆摘要：判别式题目需要分情况讨论'}],
        )
        plan_p = self.student.plan_generation(sid, practice2)
        self.assertEqual(plan_p['history'], [])
        all_p = plan_p['system'] + '\n' + plan_p['prompt']
        self.assertIn('新选记忆摘要：判别式题目需要分情况讨论', plan_p['prompt'])
        self.assertIn('学习记忆摘要', plan_p['prompt'])
        for forbidden in ('旧练习回答', '旧教练回答', '旧教练提问', '新教练提问', '旧记忆摘要', '旧档案摘要',
                          '旧练习建议', '旧教练建议', '要不要看解析', '整理本'):
            self.assertNotIn(forbidden, all_p, forbidden)

        # 教师一次性设计 + 追问：只上传目标结果及其先前追问，不携带会话内其他无关讨论。
        tsid = self.teacher.create_session({})['session']['id']
        d1 = turn_roundtrip(self.teacher, tsid, 'design', '目标设计请求：设计函数单调性新课', '目标设计结果：教学目标甲乙丙。')
        turn_roundtrip(self.teacher, tsid, 'discussion', '无关讨论请求：课堂纪律怎么管？', '无关讨论回答：建立规则。')
        f1 = start_turn(self.teacher, tsid, 'design', '追问请求：给目标设计加一个导入活动', followUp=True)
        plan_f = self.teacher.plan_generation(tsid, f1)
        hist = '\n'.join(m['content'] for m in plan_f['history'])
        all_f = plan_f['system'] + '\n' + plan_f['prompt'] + '\n' + hist
        self.assertIn('目标设计结果：教学目标甲乙丙。', hist)
        self.assertIn('目标设计请求：设计函数单调性新课', hist)
        self.assertIn('追问目标结果', hist)
        self.assertIn('本会话第 1 轮「备课设计」', hist)
        self.assertIn('追问请求：给目标设计加一个导入活动', plan_f['prompt'])
        self.assertNotIn('无关讨论请求', all_f)
        self.assertNotIn('无关讨论回答', all_f)
        self.assertNotIn('课堂纪律', all_f)
        # 教师请求同样携带智能输入建议协议，但不携带学生档案/记忆。
        self.assertIn('FINEDU_SUGGESTION', plan_f['system'])
        self.assertNotIn('学习档案', all_f)
        self.assertEqual(self.student.get_turn(old_coach)['turn']['state'], 'completed')

        # 教师讨论多轮：历史仅包含本会话已完成的讨论轮次，按时间顺序。
        ds1 = turn_roundtrip(self.teacher, tsid, 'discussion', '讨论第一轮：分数引入', '讨论第一轮回答：用披萨。')
        ds2 = turn_roundtrip(self.teacher, tsid, 'discussion', '讨论第二轮：分数比较', '讨论第二轮回答：用通分。')
        d3 = start_turn(self.teacher, tsid, 'discussion', '讨论第三轮：分数加减')
        plan_d = self.teacher.plan_generation(tsid, d3)
        # 讨论为多轮：本会话所有已完成讨论轮次按时间顺序进入历史（含第 2 轮的课堂纪律讨论）。
        self.assertEqual([m['role'] for m in plan_d['history']], ['user', 'assistant'] * 3)
        htxt = '\n'.join(m['content'] for m in plan_d['history'])
        self.assertIn('课堂纪律怎么管', htxt)
        self.assertIn('讨论第一轮：分数引入', htxt)
        self.assertIn('讨论第一轮回答：用披萨。', htxt)
        self.assertIn('讨论第二轮：分数比较', htxt)
        self.assertNotIn('目标设计结果', htxt)
        self.assertIn('相关历史｜来源', htxt)

    def test_plan_requires_active_turn_and_validates_generation_owner(self) -> None:
        sid = self.student.create_session({})['session']['id']
        tid = turn_roundtrip(self.student, sid, 'coach', '问题', '回答')
        with self.assertRaises(StudioConflict) as ctx:
            self.student.plan_generation(sid, tid)
        self.assertEqual(ctx.exception.message, TURN_FINISHED_MESSAGE)
        with self.assertRaises(StudioNotFound):
            self.student.plan_generation(sid, 'missing-turn')
        with self.assertRaises(StudioNotFound):
            self.student.plan_generation('missing-session', tid)
        t2 = start_turn(self.student, sid, 'coach', '第二轮问题')
        other = self.student.create_session({})['session']['id']
        with self.assertRaises(StudioNotFound):
            self.student.plan_generation(other, t2)


class StudioExportTests(StudioBase):
    def test_student_export_only_allowed_actions_and_no_suggestion_or_hidden(self) -> None:
        sid = self.student.create_session({})['session']['id']
        self.student.patch_session(sid, {'title': '导出测试会话'})
        coach = turn_roundtrip(self.student, sid, 'coach', '教练问题', '教练干净回答',
                               suggestion='教练建议不应导出', meta={'subject': '数学', 'topic': '方程'})
        practice = turn_roundtrip(self.student, sid, 'practice', '练习问题', '练习干净回答',
                                  suggestion='练习建议不应导出')
        review = turn_roundtrip(self.student, sid, 'review', '点评问题', '点评干净回答', suggestion='点评建议不应导出')
        failed = start_turn(self.student, sid, 'coach', '失败问题')
        self.student.fail_turn(failed, {'state': 'failed', 'error': '内部失败原因不应导出'})
        cancelled = start_turn(self.student, sid, 'coach', '取消问题')
        self.student.fail_turn(cancelled, {'state': 'cancelled'})
        pending = start_turn(self.student, sid, 'practice', '未完成问题')

        default_export = self.student.export_session(sid)
        self.assertEqual(default_export['title'], '导出测试会话')
        self.assertEqual(default_export['role'], 'student')
        self.assertFalse(default_export['includeResults'])
        self.assertTrue(default_export['exportedAt'])
        self.assertEqual(len(default_export['dialogue']), 1)
        self.assertEqual(default_export['results'], [])
        d = default_export['dialogue'][0]
        self.assertEqual(d['turnId'], coach)
        self.assertEqual(d['action'], 'coach')
        self.assertEqual(d['actionLabel'], '学习教练')
        self.assertEqual([m['role'] for m in d['messages']], ['user', 'assistant'])
        self.assertEqual([m['roleLabel'] for m in d['messages']], ['学生', 'AI 助手'])
        self.assertEqual(d['messages'][0]['content'], '教练问题')
        self.assertEqual(d['messages'][1]['content'], '教练干净回答')

        full = self.student.export_session(sid, True)
        self.assertTrue(full['includeResults'])
        self.assertEqual([t['turnId'] for t in full['dialogue']], [coach])
        self.assertEqual([t['turnId'] for t in full['results']], [practice, review])
        self.assertEqual([t['action'] for t in full['results']], ['practice', 'review'])
        dumped = json.dumps(full, ensure_ascii=False) + json.dumps(default_export, ensure_ascii=False)
        for forbidden in ('建议不应导出', '内部失败原因不应导出', '失败问题', '取消问题', '未完成问题',
                          'FINEDU', 'suggestion', 'reasoning', 'thought', 'meta'):
            self.assertNotIn(forbidden, dumped, forbidden)
        self.assertNotIn('suggestion', json.dumps(full, ensure_ascii=False))
        # 导出不含轮次状态/错误字段，也不泄露 failed 轮次。
        self.assertNotIn('state', d)
        self.assertNotIn('error', d)
        self.assertTrue(failed and cancelled and pending)

    def test_teacher_export_dialogue_results_and_follow_up(self) -> None:
        sid = self.teacher.create_session({})['session']['id']
        design = turn_roundtrip(self.teacher, sid, 'design', '设计请求', '设计结果正文。')
        follow = start_turn(self.teacher, sid, 'design', '设计追问请求', followUp=True)
        finish_turn(self.teacher, sid, follow, '设计追问结果正文。')
        disc = turn_roundtrip(self.teacher, sid, 'discussion', '讨论请求', '讨论回答正文。')
        exercise = turn_roundtrip(self.teacher, sid, 'exercise', '练习请求', '练习结果正文。')
        feedback = turn_roundtrip(self.teacher, sid, 'feedback', '点评请求', '点评结果正文。')
        failed = start_turn(self.teacher, sid, 'design', '失败设计')
        self.teacher.fail_turn(failed, {'state': 'failed'})

        default_export = self.teacher.export_session(sid)
        self.assertEqual(default_export['role'], 'teacher')
        self.assertEqual([t['turnId'] for t in default_export['dialogue']], [disc])
        self.assertEqual(default_export['results'], [])
        # 讨论消息角色标签为 教师 / AI 助手。
        self.assertEqual([m['roleLabel'] for m in default_export['dialogue'][0]['messages']], ['教师', 'AI 助手'])

        full = self.teacher.export_session(sid, True)
        self.assertEqual([t['turnId'] for t in full['dialogue']], [disc])
        self.assertEqual([t['turnId'] for t in full['results']], [design, follow, exercise, feedback])
        follow_export = full['results'][1]
        self.assertTrue(follow_export['isFollowUp'])
        self.assertEqual(follow_export['targetTurnId'], design)
        self.assertEqual(follow_export['messages'][1]['content'], '设计追问结果正文。')
        dumped = json.dumps(full, ensure_ascii=False)
        self.assertNotIn('失败设计', dumped)
        self.assertNotIn('FINEDU', dumped)
        self.assertNotIn('suggestion', dumped)
        self.assertNotIn('失败', dumped)
        self.assertTrue(exercise and feedback)


class StudioNotebookTests(StudioBase):
    def test_tags_crud_builtin_duplicates_and_delete_keeps_entries(self) -> None:
        tags0 = self.student.list_tags()
        self.assertEqual(tags0['builtin'], ['易忘', '积累'])
        self.assertEqual([t['name'] for t in tags0['items'][:2]], ['易忘', '积累'])
        self.assertTrue(all(t['builtin'] for t in tags0['items'][:2]))
        self.assertEqual(len(tags0['items']), 2)

        created = self.student.create_tag({'name': '函数'})['tag']
        self.assertEqual(created['name'], '函数')
        self.assertFalse(created['builtin'])
        with self.assertRaises(StudioConflict) as ctx:
            self.student.create_tag({'name': '函数'})
        self.assertEqual(ctx.exception.message, DUPLICATE_TAG_MESSAGE)
        with self.assertRaises(StudioConflict):
            self.student.create_tag({'name': ' 函数 '})
        with self.assertRaises(StudioConflict):
            self.student.create_tag({'name': '易忘'})
        with self.assertRaises(StudioInvalid):
            self.student.create_tag({'name': '   '})
        with self.assertRaises(StudioInvalid):
            self.student.create_tag({'name': 'x' * 21})
        with self.assertRaises(StudioInvalid):
            self.student.create_tag({'name': 123})

        # 新建标签按创建顺序排在 2 个内置标签后。
        second = self.student.create_tag({'name': '方程'})['tag']
        third = self.student.create_tag({'name': '几何'})['tag']
        names = [t['name'] for t in self.student.list_tags()['items']]
        self.assertEqual(names, ['易忘', '积累', '函数', '方程', '几何'])

        # 未知标签 id 拒绝；条目引用已有标签；重命名后条目自动显示新名称。
        with self.assertRaises(StudioInvalid):
            self.student.create_entry({'blocks': [{'type': 'text', 'text': '带标签条目'}],
                                       'tags': [created['id'], 'missing-tag']})
        entry = self.student.create_entry({'blocks': [{'type': 'text', 'text': '带标签条目'}],
                                           'tags': [created['id']]})['entry']
        self.assertEqual([t['name'] for t in entry['tags']], ['函数'])

        # 重命名为已存在名称：409，不重复。
        with self.assertRaises(StudioConflict) as ctx:
            self.student.rename_tag(second['id'], {'name': '函数'})
        self.assertEqual(ctx.exception.message, DUPLICATE_TAG_MESSAGE)
        with self.assertRaises(StudioConflict):
            self.student.rename_tag(second['id'], {'name': '易忘'})
        # 重命名为自身（大小写/空白变化）允许，不视为重复。
        same = self.student.rename_tag(second['id'], {'name': '方程'})['tag']
        self.assertEqual(same['name'], '方程')
        renamed = self.student.rename_tag(created['id'], {'name': '函数与图像'})['tag']
        self.assertEqual(renamed['name'], '函数与图像')
        got = self.student.get_entry(entry['id'])['entry']
        self.assertEqual([t['name'] for t in got['tags']], ['函数与图像'])
        # 内置标签也可重命名（功能上按普通标签处理，不重复）。
        builtin_id = next(t['id'] for t in tags0['items'] if t['name'] == '易忘')
        renamed_builtin = self.student.rename_tag(builtin_id, {'name': '易忘2'})['tag']
        self.assertEqual(renamed_builtin['name'], '易忘2')
        self.assertTrue(renamed_builtin['builtin'])
        self.assertEqual([t['name'] for t in self.student.list_tags()['items'][:2]], ['易忘2', '积累'])
        with self.assertRaises(StudioNotFound):
            self.student.rename_tag('missing-tag', {'name': 'x'})
        with self.assertRaises(StudioNotFound):
            self.student.delete_tag('missing-tag')

        # 未分类条目：不挂标签的条目。
        plain = self.student.create_entry({'blocks': [{'type': 'text', 'text': '没有标签的条目'}]})['entry']
        self.assertEqual(plain['tags'], [])
        uncat = self.student.list_entries({'tag': 'uncategorized'})
        self.assertEqual([e['id'] for e in uncat['items']], [plain['id']])
        uncat_cn = self.student.list_entries({'tag': '未分类'})
        self.assertEqual([e['id'] for e in uncat_cn['items']], [plain['id']])

        # 删除标签：只解除关联，不删除条目；条目变为未分类。
        self.student.delete_tag(created['id'])
        still = self.student.get_entry(entry['id'])['entry']
        self.assertEqual(still['tags'], [])
        self.assertEqual(still['plainText'], '带标签条目')
        self.assertEqual(self.student.list_entries({'tag': 'uncategorized'})['total'], 2)
        self.assertNotIn('函数与图像', [t['name'] for t in self.student.list_tags()['items']])
        # 删除未使用标签正常；再次删除该标签 404。
        self.student.delete_tag(second['id'])
        with self.assertRaises(StudioNotFound):
            self.student.delete_tag(second['id'])
        # 重新创建同名标签（旧标签删除后允许）。
        recreated = self.student.create_tag({'name': '方程'})['tag']
        self.assertNotEqual(recreated['id'], second['id'])
        # 条目最多 20 个标签；重复 tagId 去重。
        many = [self.student.create_tag({'name': f'批量标签{i:02d}'})['tag']['id'] for i in range(20)]
        dup_entry = self.student.create_entry({'blocks': [{'type': 'text', 'text': '多标签条目'}], 'tags': many + [many[0]]})['entry']
        self.assertEqual(len(dup_entry['tags']), 20)
        with self.assertRaises(StudioInvalid):
            self.student.create_entry({'blocks': [{'type': 'text', 'text': '超限标签条目'}], 'tags': many + [recreated['id']]})
        self.assertTrue(third)

    def test_entries_richtext_blocks_crud_duplicate_and_mastery(self) -> None:
        asset = upload_png(self.student, '图示.png')
        blocks = [
            {'type': 'text', 'text': '第一段正文'},
            {'type': 'formula', 'latex': 'x^2+1', 'fallback': 'x²+1'},
            {'type': 'table', 'rows': [['项目', '数值'], ['甲', '1']]},
            {'type': 'code', 'language': 'python', 'text': 'print(1)'},
            {'type': 'list', 'ordered': True, 'items': ['第一条', '第二条']},
            {'type': 'quote', 'text': '引用一句话'},
            {'type': 'image', 'assetId': asset['assetId'], 'name': '图示.png', 'alt': '配图替代文字'},
        ]
        created = self.student.create_entry({
            'blocks': blocks, 'note': '这是备注', 'subject': '数学', 'topic': '代数',
            'mastery': 'fuzzy', 'tags': [],
        })
        self.assertFalse(created['duplicate'])
        entry = created['entry']
        self.assertEqual([b['type'] for b in entry['blocks']], ['text', 'formula', 'table', 'code', 'list', 'quote', 'image'])
        self.assertEqual(entry['blocks'][0], {'type': 'text', 'text': '第一段正文'})
        self.assertEqual(entry['blocks'][1], {'type': 'formula', 'latex': 'x^2+1', 'fallback': 'x²+1'})
        self.assertEqual(entry['blocks'][2]['rows'], [['项目', '数值'], ['甲', '1']])
        self.assertIn('项目 | 数值', entry['blocks'][2]['text'])
        self.assertEqual(entry['blocks'][3], {'type': 'code', 'language': 'python', 'text': 'print(1)'})
        self.assertEqual(entry['blocks'][4], {'type': 'list', 'ordered': True, 'items': ['第一条', '第二条']})
        self.assertEqual(entry['blocks'][5], {'type': 'quote', 'text': '引用一句话'})
        self.assertEqual(entry['blocks'][6]['assetId'], asset['assetId'])
        self.assertEqual(entry['blocks'][6]['alt'], '配图替代文字')
        # plainText 汇总可见文本。
        for fragment in ('第一段正文', 'x²+1', '项目', 'print(1)', '第一条', '引用一句话', '配图替代文字'):
            self.assertIn(fragment, entry['plainText'])
        self.assertEqual(entry['note'], '这是备注')
        self.assertEqual(entry['subject'], '数学')
        self.assertEqual(entry['topic'], '代数')
        self.assertEqual(entry['mastery'], 'fuzzy')
        self.assertEqual(entry['masteryLabel'], '模糊')
        self.assertEqual(entry['sourceState'], 'none')
        self.assertIsNone(entry['source'])
        self.assertEqual(entry['tags'], [])
        self.assertEqual(entry['createdAt'], entry['updatedAt'])

        # 相同内容再次创建：返回已存在条目（duplicate=true），不新增、不改原条目。
        dup = self.student.create_entry({'blocks': blocks, 'note': '不同备注不应覆盖', 'subject': '物理'})
        self.assertTrue(dup['duplicate'])
        self.assertEqual(dup['entry']['id'], entry['id'])
        self.assertEqual(dup['message'], DUPLICATE_NOTE_MESSAGE)
        self.assertEqual(dup['entry']['note'], '这是备注')
        self.assertEqual(self.student.list_entries()['total'], 1)
        # 不同图片块（同资产同说明）仍视为相同内容；文案不同则不是重复。
        other = self.student.create_entry({'blocks': [{'type': 'text', 'text': '第一段正文'}, {'type': 'text', 'text': '附加'}], 'subject': '数学'})
        self.assertFalse(other['duplicate'])
        self.assertEqual(self.student.list_entries()['total'], 2)
        # 编辑成与已有条目重复：409。
        with self.assertRaises(StudioConflict) as ctx:
            self.student.patch_entry(other['entry']['id'], {'blocks': blocks})
        self.assertEqual(ctx.exception.message, DUPLICATE_NOTE_MESSAGE)

        # 更新：备注/学科/主题/掌握度/标签；时间更新。
        tags = self.student.list_tags()['items']
        updated = self.student.patch_entry(entry['id'], {
            'note': '更新后的备注', 'subject': '物理', 'topic': '力学', 'mastery': 'understood',
            'tags': [tags[0]['id'], tags[1]['id']],
        })['entry']
        self.assertEqual(updated['note'], '更新后的备注')
        self.assertEqual((updated['subject'], updated['topic']), ('物理', '力学'))
        self.assertEqual((updated['mastery'], updated['masteryLabel']), ('understood', '懂了'))
        self.assertEqual([t['name'] for t in updated['tags']], ['易忘', '积累'])
        self.assertEqual([b['type'] for b in updated['blocks']], [b['type'] for b in blocks])
        self.assertGreaterEqual(updated['updatedAt'], entry['updatedAt'])
        # 显式清空 note 回退为空字符串；非法 mastery/类型 报 422。
        cleared = self.student.patch_entry(entry['id'], {'note': None})['entry']
        self.assertEqual(cleared['note'], '')
        with self.assertRaises(StudioInvalid):
            self.student.patch_entry(entry['id'], {'mastery': 'mastered'})
        with self.assertRaises(StudioInvalid):
            self.student.patch_entry(entry['id'], {'blocks': []})
        with self.assertRaises(StudioInvalid):
            self.student.patch_entry(entry['id'], {'blocks': [{'type': 'video', 'url': 'x'}]})
        with self.assertRaises(StudioInvalid):
            self.student.patch_entry(entry['id'], {'blocks': [{'type': 'table', 'rows': [['a', 'b'], ['c']]}]})
        with self.assertRaises(StudioInvalid):
            self.student.patch_entry(entry['id'], {'note': 123})
        with self.assertRaises(StudioInvalid):
            self.student.create_entry({'blocks': 'not-a-list'})
        with self.assertRaises(StudioNotFound):
            self.student.patch_entry('missing-entry', {'note': 'x'})
        with self.assertRaises(StudioNotFound):
            self.student.get_entry('missing-entry')

        # 单独更新掌握度。
        m = self.student.set_mastery(other['entry']['id'], {'mastery': 'unfamiliar'})['entry']
        self.assertEqual((m['mastery'], m['masteryLabel']), ('unfamiliar', '不熟'))
        m2 = self.student.set_mastery(other['entry']['id'], {'mastery': 'unmarked'})['entry']
        self.assertEqual(m2['masteryLabel'], '未标记')
        with self.assertRaises(StudioInvalid):
            self.student.set_mastery(other['entry']['id'], {'mastery': 'bad'})
        with self.assertRaises(StudioNotFound):
            self.student.set_mastery('missing-entry', {'mastery': 'fuzzy'})

        # 不存在的条目/未知动作。
        with self.assertRaises(StudioNotFound):
            self.student.entry_source('missing-entry', {'action': 'check'})
        with self.assertRaises(StudioInvalid):
            self.student.entry_source(entry['id'], {'action': 'unknown'})

        # 删除：404 之后；资产仅在被引用时保留。
        removed = self.student.delete_entry(entry['id'])
        self.assertEqual(removed, {'deleted': True, 'id': entry['id']})
        with self.assertRaises(StudioNotFound):
            self.student.get_entry(entry['id'])
        with self.assertRaises(StudioNotFound):
            self.student.delete_entry(entry['id'])

    def test_assets_two_phase_encryption_cleanup_and_refs(self) -> None:
        asset = upload_png(self.student, '第一次上传.png')
        aid = asset['assetId']
        self.assertEqual(asset['mime'], 'image/png')
        self.assertEqual(asset['name'], '第一次上传.png')
        path = self.root / 'studio' / 'student' / 'assets' / f'{aid}.dpapi'
        self.assertTrue(path.is_file())
        sealed = path.read_bytes()
        self.assertNotIn(PNG_BYTES, sealed)
        self.assertNotIn(b'STUDIO-IMAGE-SECRET', sealed)
        self.assertEqual(self.student.get_asset(aid)['data'], base64.b64encode(PNG_BYTES).decode('ascii'))

        # 两阶段：上传后未被引用；此时可直接删除资产。
        unreferenced = upload_png(self.student, '未引用.png', raw=b'\x89PNG\r\n\x1a\n' + b'UNREF')
        self.assertEqual(self.student.delete_asset(unreferenced['assetId']), {'deleted': True, 'id': unreferenced['assetId']})
        self.assertFalse((self.root / 'studio' / 'student' / 'assets' / f"{unreferenced['assetId']}.dpapi").exists())
        with self.assertRaises(StudioNotFound):
            self.student.get_asset(unreferenced['assetId'])
        with self.assertRaises(StudioNotFound):
            self.student.delete_asset(unreferenced['assetId'])
        # 资产被条目引用后不可删除。
        e1 = self.student.create_entry({'blocks': [{'type': 'image', 'assetId': aid, 'name': '第一次上传.png', 'alt': '图一'}]})['entry']
        with self.assertRaises(StudioConflict) as ctx:
            self.student.delete_asset(aid)
        self.assertEqual(ctx.exception.message, '图片正被整理本条目引用，无法删除。')
        # 同一资产被两个条目引用：删掉第一个不影响资产；删掉第二个才清理。
        e2 = self.student.create_entry({'blocks': [{'type': 'text', 'text': '另一条'}, {'type': 'image', 'assetId': aid, 'name': '第一次上传.png', 'alt': '图二'}]})['entry']
        self.assertEqual(self.student.asset_usage(aid), 2)
        self.student.delete_entry(e1['id'])
        self.assertTrue(path.exists())
        self.assertEqual(self.student.asset_usage(aid), 1)
        self.assertEqual(self.student.get_asset(aid)['mime'], 'image/png')
        self.student.delete_entry(e2['id'])
        self.assertFalse(path.exists())
        with self.assertRaises(StudioNotFound):
            self.student.get_asset(aid)
        self.assertEqual(self.student.asset_usage(aid), 0)

        # 编辑条目移除图片块 → 无引用资产被清理；新增图片 → 保留。
        a2 = upload_png(self.student, '编辑前.png', raw=b'\x89PNG\r\n\x1a\n' + b'EDIT-ONE')
        a3 = upload_png(self.student, '编辑后.png', raw=b'\x89PNG\r\n\x1a\n' + b'EDIT-TWO')
        e3 = self.student.create_entry({'blocks': [{'type': 'text', 'text': '编辑测试'}, {'type': 'image', 'assetId': a2['assetId'], 'name': '编辑前.png'}]})['entry']
        p2 = self.root / 'studio' / 'student' / 'assets' / f"{a2['assetId']}.dpapi"
        p3 = self.root / 'studio' / 'student' / 'assets' / f"{a3['assetId']}.dpapi"
        self.assertTrue(p2.exists())
        edited = self.student.patch_entry(e3['id'], {'blocks': [{'type': 'text', 'text': '编辑测试'}, {'type': 'image', 'assetId': a3['assetId'], 'name': '编辑后.png'}]})['entry']
        self.assertFalse(p2.exists())
        self.assertTrue(p3.exists())
        self.assertEqual(edited['blocks'][1]['assetId'], a3['assetId'])
        with self.assertRaises(StudioNotFound):
            self.student.get_asset(a2['assetId'])
        # 图片块引用不存在的资产：422 安全文案。
        with self.assertRaises(StudioInvalid) as ctx:
            self.student.create_entry({'blocks': [{'type': 'image', 'assetId': '0' * 32, 'name': '不存在.png'}]})
        self.assertIn('图片不存在或已失效', ctx.exception.message)
        with self.assertRaises(StudioInvalid):
            self.student.create_entry({'blocks': [{'type': 'image', 'assetId': '../../etc/passwd', 'name': 'x.png'}]})
        # 上传校验：MIME、base64、空数据、大小、名称。
        bad_uploads = [
            {'name': 'a.svg', 'mime': 'image/svg+xml', 'data': 'aGVsbG8='},
            {'name': 'a.png', 'mime': 'image/png', 'data': 'not-base64!!'},
            {'name': 'a.png', 'mime': 'image/png', 'data': ''},
            {'name': '', 'mime': 'image/png', 'data': 'aGVsbG8='},
            {'name': 'x' * 121 + '.png', 'mime': 'image/png', 'data': 'aGVsbG8='},
        ]
        for raw in bad_uploads:
            with self.assertRaises(StudioInvalid):
                self.student.upload_asset(raw)
        # 名称只保存文件名：路径部分被剥离而不是落盘。
        sanitized = self.student.upload_asset({'name': '../evil.png', 'mime': 'image/png', 'data': 'aGVsbG8='})
        self.assertEqual(sanitized['name'], 'evil.png')
        # data URL 前缀可接受。
        data_url = 'data:image/png;base64,' + base64.b64encode(b'\x89PNG\r\n\x1a\nDATAURL').decode('ascii')
        ok = self.student.upload_asset({'name': 'data-url.png', 'mime': 'image/png', 'data': data_url})
        self.assertEqual(base64.b64decode(self.student.get_asset(ok['assetId'])['data']), b'\x89PNG\r\n\x1a\nDATAURL')
        # 路径穿越/非法 ID 查询：404，不读取任意文件。
        for bad_id in ('../../sessions', '..', 'a/b', '0' * 31):
            with self.assertRaises(StudioNotFound):
                self.student.get_asset(bad_id)

    def test_entry_source_validity_retained_and_clear(self) -> None:
        sid = self.student.create_session({})['session']['id']
        tid = turn_roundtrip(self.student, sid, 'coach', '来源问题：怎么判断奇偶函数？', '来源回答：看定义域与 f(-x)。')
        turn = self.student.get_turn(tid)['turn']
        mid = turn['assistantMessage']['id']
        source = {'sessionId': sid, 'turnId': tid, 'messageId': mid, 'question': '来源问题：怎么判断奇偶函数？',
                  'at': turn['assistantMessage']['createdAt']}
        entry = self.student.create_entry({'blocks': [{'type': 'text', 'text': '保存自回答的条目'}], 'source': source})['entry']
        self.assertEqual(entry['sourceState'], 'valid')
        self.assertEqual(entry['source']['sessionId'], sid)
        self.assertEqual(entry['source']['turnId'], tid)
        self.assertEqual(entry['source']['messageId'], mid)
        self.assertEqual(entry['source']['question'], '来源问题：怎么判断奇偶函数？')
        checked = self.student.entry_source(entry['id'], {'action': 'check'})['entry']
        self.assertEqual(checked['sourceState'], 'valid')
        # 删除来源会话：条目保留、来源快照保留（含问题、时间），状态变为 invalid。
        self.student.delete_session(sid)
        invalid = self.student.get_entry(entry['id'])['entry']
        self.assertEqual(invalid['plainText'], '保存自回答的条目')
        self.assertEqual(invalid['sourceState'], 'invalid')
        self.assertEqual(invalid['source']['sessionId'], sid)
        self.assertEqual(invalid['source']['question'], '来源问题：怎么判断奇偶函数？')
        self.student.entry_source(entry['id'], {'action': 'check'})
        self.assertEqual(self.student.get_entry(entry['id'])['entry']['sourceState'], 'invalid')
        # 清除来源：快照清空，条目仍在，状态 cleared。
        cleared = self.student.entry_source(entry['id'], {'action': 'clear'})['entry']
        self.assertIsNone(cleared['source'])
        self.assertEqual(cleared['sourceState'], 'cleared')
        self.assertEqual(cleared['plainText'], '保存自回答的条目')
        self.assertEqual(self.student.list_entries()['total'], 1)
        # 编辑来源：重新关联有效来源；传入不存在的来源 ID 仍保存，但状态 invalid。
        sid2 = self.student.create_session({})['session']['id']
        t2 = turn_roundtrip(self.student, sid2, 'practice', '练习来源问题', '练习来源回答')
        mid2 = self.student.get_turn(t2)['turn']['assistantMessage']['id']
        revalid = self.student.patch_entry(entry['id'], {'source': {'sessionId': sid2, 'turnId': t2, 'messageId': mid2}})['entry']
        self.assertEqual(revalid['sourceState'], 'valid')
        self.assertEqual(revalid['source']['question'], '')
        bogus = self.student.patch_entry(entry['id'], {'source': {'sessionId': 's', 'turnId': 't', 'messageId': 'm', 'question': '旧问题'}})['entry']
        self.assertEqual(bogus['sourceState'], 'invalid')
        self.assertEqual(bogus['source']['question'], '旧问题')
        # 显式 patch source=None 等价于清除，状态 cleared。
        cleared2 = self.student.patch_entry(entry['id'], {'source': None})['entry']
        self.assertIsNone(cleared2['source'])
        self.assertEqual(cleared2['sourceState'], 'cleared')
        # 非法来源结构 422。
        for bad in ({'sessionId': sid2}, {'sessionId': '', 'turnId': 't', 'messageId': 'm'}, 'string-source'):
            with self.assertRaises(StudioInvalid):
                self.student.patch_entry(entry['id'], {'source': bad})
        # notebook_meta 统计。
        meta = self.student.notebook_meta()
        self.assertEqual(meta['total'], 1)
        self.assertEqual(meta['subjects'], ['未分类'])
        self.assertEqual(meta['uncategorized'], 1)
        self.assertEqual(meta['byMastery'], {'unfamiliar': 0, 'fuzzy': 0, 'understood': 0, 'unmarked': 1})
        self.assertEqual([t['name'] for t in meta['tags'][:2]], ['易忘', '积累'])

    def test_filters_search_sort_and_pagination_over_100_entries(self) -> None:
        tag_func = self.student.create_tag({'name': '函数'})['tag']
        tag_geom = self.student.create_tag({'name': '几何'})['tag']
        subjects = ['数学', '物理', '英语']
        masteries = ['unfamiliar', 'fuzzy', 'understood', 'unmarked']
        created_ids: list[str] = []
        for i in range(110):
            subject = subjects[i % 3]
            mastery = masteries[i % 4]
            body = f'条目正文编号{i:03d} 主题词{("甲" if i % 2 == 0 else "乙")}'
            note = f'备注内容{i:03d}' if i % 5 == 0 else ''
            tags: list[str] = []
            if i < 30:
                tags = [tag_func['id']]
            elif i < 50:
                tags = [tag_func['id'], tag_geom['id']]
            elif i < 60:
                tags = [tag_geom['id']]
            raw = {'blocks': [{'type': 'text', 'text': body}], 'subject': subject, 'topic': f'知识点{i:03d}',
                   'mastery': mastery, 'tags': tags, 'note': note}
            result = self.student.create_entry(raw)
            self.assertFalse(result['duplicate'], i)
            created_ids.append(result['entry']['id'])
        self.assertEqual(len(set(created_ids)), 110)

        # 分页：pageSize 50，共 3 页（50/50/10），无重无漏。
        all_ids: list[str] = []
        page = 1
        pages_seen: list[tuple[int, bool]] = []
        while True:
            res = self.student.list_entries({'page': page, 'pageSize': 50, 'sort': 'time'})
            self.assertEqual(res['total'], 110)
            self.assertEqual(res['page'], page)
            self.assertEqual(res['pageSize'], 50)
            pages_seen.append((len(res['items']), res['hasMore']))
            all_ids.extend(e['id'] for e in res['items'])
            if not res['hasMore']:
                break
            page += 1
        self.assertEqual(pages_seen, [(50, True), (50, True), (10, False)])
        self.assertEqual(len(all_ids), 110)
        self.assertEqual(len(set(all_ids)), 110)
        self.assertEqual(set(all_ids), set(created_ids))
        # 默认分页 20 条；最后一页之后为空；pageSize>100 报 422。
        first = self.student.list_entries({})
        self.assertEqual((first['page'], first['pageSize'], len(first['items']), first['sort']), (1, 20, 20, 'subject'))
        self.assertEqual(first['filters'], {'tag': 'all', 'subject': 'all', 'mastery': 'all', 'query': ''})
        beyond = self.student.list_entries({'page': 99, 'pageSize': 20})
        self.assertEqual((beyond['items'], beyond['hasMore']), ([], False))
        with self.assertRaises(StudioInvalid):
            self.student.list_entries({'pageSize': 101})
        with self.assertRaises(StudioInvalid):
            self.student.list_entries({'sort': 'unknown'})
        with self.assertRaises(StudioInvalid):
            self.student.list_entries({'mastery': 'bogus'})

        # 筛选：学科、掌握度、标签（按 id / 名称 / 未分类）、组合。
        math = self.student.list_entries({'subject': '数学', 'pageSize': 100})
        self.assertEqual(math['total'], 37)  # i%3==0 → 0..108: 37 个
        self.assertTrue(all(e['subject'] == '数学' for e in math['items']))
        fuzzy = self.student.list_entries({'mastery': 'fuzzy', 'pageSize': 100})
        self.assertEqual(fuzzy['total'], 28)  # i%4==1: 1..109 → 28 个
        self.assertTrue(all(e['mastery'] == 'fuzzy' and e['masteryLabel'] == '模糊' for e in fuzzy['items']))
        by_tag_id = self.student.list_entries({'tag': tag_func['id'], 'pageSize': 100})
        self.assertEqual(by_tag_id['total'], 50)
        by_tag_name = self.student.list_entries({'tag': '函数', 'pageSize': 100})
        self.assertEqual([e['id'] for e in by_tag_name['items']], [e['id'] for e in by_tag_id['items']])
        by_tag_geom = self.student.list_entries({'tag': '几何', 'pageSize': 100})
        self.assertEqual(by_tag_geom['total'], 30)
        uncategorized = self.student.list_entries({'tag': 'uncategorized', 'pageSize': 100})
        self.assertEqual(uncategorized['total'], 50)
        self.assertTrue(all(e['tags'] == [] for e in uncategorized['items']))
        combo = self.student.list_entries({'subject': '数学', 'tag': tag_func['id'], 'mastery': 'fuzzy', 'pageSize': 100})
        for e in combo['items']:
            self.assertEqual(e['subject'], '数学')
            self.assertEqual(e['mastery'], 'fuzzy')
            self.assertTrue(any(t['name'] == '函数' for t in e['tags']))
        self.assertEqual(combo['total'], len(combo['items']))
        self.assertGreater(combo['total'], 0)
        self.assertEqual(self.student.list_entries({'tag': '不存在标签'})['total'], 0)

        # 搜索：正文、备注、主题、标签名；大小写不敏感；无结果。
        s1 = self.student.list_entries({'query': '编号042', 'pageSize': 100})
        self.assertEqual(s1['total'], 1)
        self.assertEqual(s1['items'][0]['topic'], '知识点042')
        self.assertEqual(s1['filters']['query'], '编号042')
        s_note = self.student.list_entries({'query': '备注内容040', 'pageSize': 100})
        self.assertEqual(s_note['total'], 1)
        s_topic = self.student.list_entries({'query': '知识点109', 'pageSize': 100})
        self.assertEqual(s_topic['total'], 1)
        s_tag = self.student.list_entries({'query': '几何', 'pageSize': 100})
        self.assertEqual(s_tag['total'], 30)  # 仅通过标签名匹配到 30 条；正文不含“几何”
        s_tag2 = self.student.list_entries({'query': '主题词甲', 'pageSize': 100})
        self.assertEqual(s_tag2['total'], 55)  # i 偶数 55 个
        self.assertEqual(self.student.list_entries({'query': '绝不存在XYZ'})['total'], 0)
        self.assertEqual(self.student.list_entries({'query': '编号042', 'subject': '物理'})['total'], 0)
        self.assertEqual(self.student.list_entries({'query': '编号042', 'subject': '数学'})['total'], 1)
        with self.assertRaises(StudioInvalid):
            self.student.list_entries({'query': 'x' * 101})

        # 排序：subject 分组（同科内新条目在前）；time 最新在前；mastery 按 不熟→模糊→懂了→未标记；category 有标签在前。
        by_subject = self.student.list_entries({'sort': 'subject', 'pageSize': 100})
        subj_seq = [e['subject'] for e in by_subject['items']]
        self.assertEqual(subj_seq, sorted(subj_seq))
        math_items = [e for e in by_subject['items'] if e['subject'] == '数学']
        self.assertEqual(math_items[0]['topic'], '知识点108')  # 数学中最新创建（i=108）排最前
        by_time = self.student.list_entries({'sort': 'time', 'pageSize': 100})
        times = [max(e['updatedAt'], e['createdAt']) for e in by_time['items']]
        self.assertEqual(times, sorted(times, reverse=True))
        self.assertEqual(by_time['items'][0]['id'], created_ids[-1])
        by_mastery = self.student.list_entries({'sort': 'mastery', 'pageSize': 100})
        ranks = {'unfamiliar': 0, 'fuzzy': 1, 'understood': 2, 'unmarked': 3}
        rseq = [ranks[e['mastery']] for e in by_mastery['items']]
        self.assertEqual(rseq, sorted(rseq))
        self.assertEqual(by_mastery['items'][0]['mastery'], 'unfamiliar')
        by_category = self.student.list_entries({'sort': 'category', 'pageSize': 100})
        cat_has = [bool(e['tags']) for e in by_category['items']]
        self.assertEqual(cat_has, sorted(cat_has, reverse=True))
        self.assertTrue(all(e['tags'] for e in by_category['items'][:60]))
        self.assertTrue(all(not e['tags'] for e in by_category['items'][60:]))

        # 元数据统计。
        meta = self.student.notebook_meta()
        self.assertEqual(meta['total'], 110)
        self.assertEqual(meta['subjects'], sorted(subjects))
        self.assertEqual(meta['uncategorized'], 50)
        self.assertEqual(sum(meta['byMastery'].values()), 110)
        self.assertEqual(meta['byMastery']['fuzzy'], 28)
        self.assertEqual(meta['byMastery']['unfamiliar'], 28)
        self.assertEqual(meta['byMastery']['understood'], 27)
        self.assertEqual(meta['byMastery']['unmarked'], 27)
        # 未分类条目通过 tag=all 与 tag=uncategorized 区分。
        self.assertEqual(self.student.list_entries({'tag': 'all'})['total'], 110)

    def test_concurrent_entry_creation_is_thread_safe(self) -> None:
        errors: list[BaseException] = []
        ids: list[str] = []
        lock = threading.Lock()

        def worker(worker_id: int) -> None:
            try:
                for j in range(4):
                    res = self.student.create_entry({'blocks': [{'type': 'text', 'text': f'并发条目-{worker_id}-{j}'}],
                                                     'subject': '数学'})
                    with lock:
                        ids.append(res['entry']['id'])
            except BaseException as exc:  # pragma: no cover - 失败时由断言报告
                with lock:
                    errors.append(exc)

        threads = [threading.Thread(target=worker, args=(i,)) for i in range(6)]
        for t in threads:
            t.start()
        for t in threads:
            t.join(timeout=60)
        self.assertEqual(errors, [])
        self.assertEqual(len(ids), 24)
        self.assertEqual(len(set(ids)), 24)
        self.assertEqual(self.student.list_entries()['total'], 24)


class StudioCleanupTests(unittest.TestCase):
    """隐藏协议剥离与教师建议强制的补充断言（流式任意切片的详尽测试见 test_studio_core）。"""

    def test_clean_studio_answer_strips_markers_and_never_returns_protocol(self) -> None:
        raw = ('正常正文第一行。\nFINEDU_STUDIO_META: {"subject":"数学","topic":"方程"}\n'
               '第二行正文。FINEDU_SUGGESTION: {"text":"要不要再练一题巩固一下？"}')
        clean, suggestion, meta = clean_studio_answer(raw, role='student')
        self.assertEqual(clean, '正常正文第一行。\n第二行正文。')
        self.assertEqual(suggestion, '要不要再练一题巩固一下？')
        self.assertEqual(meta, {'subject': '数学', 'topic': '方程'})
        for marker in ('FINEDU_STUDIO_META', 'FINEDU_SUGGESTION', '{"subject"'):
            self.assertNotIn(marker, clean)
        # 畸形/半截空标记：剥离且不泄露，建议与识别回退为空。
        for broken in ('正文。\nFINEDU_STUDIO_META: {"subject":',
                       '正文。\nFINEDU_STUDIO_META: not-json',
                       '正文。\nFINEDU_STUDIO_META:', '正文。\nFINEDU_SUGGESTION: {"text":',
                       '正文。\nFINEDU_MEMORY: {"x":1}', '正文。\nFINEDU_STUDY: secret',
                       '正文。\nFINEDU_GRADE: {"score":1}'):
            c, s, m = clean_studio_answer(broken, role='student')
            self.assertEqual(c.strip(), '正文。', broken)
            self.assertIsNone(s, broken)
            self.assertIsNone(m, broken)
            for marker in ('FINEDU', '{"', 'not-json', 'secret', 'score'):
                self.assertNotIn(marker, c, broken)
        # 教师：与同样保留建议，且正文只留清洗后的回答。
        tclean, tsug, tmeta = clean_studio_answer(
            '教师回答。\nFINEDU_STUDIO_META: {"subject":"数学","stage":"初中","topic":"函数"}\n'
            'FINEDU_SUGGESTION: {"text":"要不要把板书设计再细化一下？"}', role='teacher')
        self.assertEqual(tclean, '教师回答。')
        self.assertEqual(tsug, '要不要把板书设计再细化一下？')
        self.assertEqual(tmeta, {'subject': '数学', 'stage': '初中', 'topic': '函数'})

    def test_subagent_protocol_scan_validation_and_storage(self) -> None:
        payload = ('kind=exercise,title=一次函数练习卷,subject=数学,grade=初二,topic=一次函数,'
                   'brief=5 道题，难度递进,reason=教师需要一套可直接打印的练习卷')
        raw = ('讨论正文。\nFINEDU_SUBAGENT: {"kind":"exercise","title":"一次函数练习卷","subject":"数学",'
               '"grade":"初二","topic":"一次函数","brief":"5 道题，难度递进",'
               '"reason":"教师需要一套可直接打印的练习卷"}')
        scanned = scan_hidden_protocols(raw, role='teacher')
        self.assertEqual(scanned['clean'], '讨论正文。')
        self.assertEqual(scanned['subagent'], {
            'kind': 'exercise', 'title': '一次函数练习卷', 'subject': '数学', 'grade': '初二',
            'topic': '一次函数', 'brief': '5 道题，难度递进', 'reason': '教师需要一套可直接打印的练习卷',
        })
        for marker in ('FINEDU', payload):
            self.assertNotIn(marker, scanned['clean'])
        # 学生侧不接受子智能体路由。
        self.assertIsNone(scan_hidden_protocols(raw, role='student')['subagent'])
        # 畸形/非法载荷一律丢弃。
        self.assertIsNone(validate_subagent('not-a-dict'))
        self.assertIsNone(validate_subagent({'kind': 'unknown', 'title': 'x'}))
        self.assertIsNone(validate_subagent({'kind': 'design'}))
        self.assertIsNone(validate_subagent({'kind': 'design', 'brief': 'bad\x01text'}))
        self.assertIsNone(validate_subagent({'kind': 'design', 'brief': '请输出 FINEDU_STUDIO_META 行'}))
        self.assertEqual(validate_subagent({'kind': 'review', 'question': '原题', 'work': '作答', 'extra': 'drop'}),
                         {'kind': 'review', 'question': '原题', 'work': '作答'})
        self.assertEqual(len(validate_subagent({'kind': 'design', 'brief': 'x' * 2000})['brief']), 1200)
        self.assertEqual(clean_studio_answer(raw, role='teacher')[0].count('FINEDU'), 0)

        # 教师备课讨论完成时保存并回显子智能体指令；学生侧不保存。
        tmp = Path(tempfile.mkdtemp(prefix='finedu-studio-store-'))
        try:
            teacher = make_store(tmp / 'data', 'teacher')
            sid = teacher.create_session({})['session']['id']
            tid = start_turn(teacher, sid, 'discussion', '帮我出一套一次函数练习卷')
            teacher.claim_generation(sid, tid)
            teacher.complete_turn(tid, answer='讨论正文。',
                                  subagent={'kind': 'exercise', 'title': '一次函数练习卷', 'topic': '一次函数'})
            view = teacher.get_turn(tid)['turn']['assistantMessage']
            self.assertEqual(view['content'], '讨论正文。')
            self.assertEqual(view['subagent']['kind'], 'exercise')
            self.assertEqual(view['subagent']['title'], '一次函数练习卷')
            # 存储为密文：落库行不含明文载荷。
            conn = sqlite3.connect(teacher.sessions_path)
            try:
                blob = conn.execute(
                    "SELECT subagent FROM messages WHERE turn_id=? AND role='assistant'", (tid,)).fetchone()[0]
            finally:
                conn.close()
            self.assertIsNotNone(blob)
            self.assertNotIn('一次函数练习卷'.encode('utf-8'), bytes(blob))

            student = make_store(tmp / 'data', 'student')
            ssid = student.create_session({})['session']['id']
            stid = start_turn(student, ssid, 'coach', '帮我出题')
            student.claim_generation(ssid, stid)
            student.complete_turn(stid, answer='回答。', subagent={'kind': 'exercise', 'title': '不应保存'})
            self.assertNotIn('subagent', student.get_turn(stid)['turn']['assistantMessage'])
        finally:
            shutil.rmtree(tmp, ignore_errors=True)

    def test_teacher_discussion_system_prompt_routes_subagent_only_for_discussion(self) -> None:
        tmp = Path(tempfile.mkdtemp(prefix='finedu-studio-store-'))
        try:
            teacher = make_store(tmp / 'data', 'teacher')
            sid = teacher.create_session({})['session']['id']
            discussion = start_turn(teacher, sid, 'discussion', '帮我给初二一次函数出一套练习卷')
            plan = teacher.plan_generation(sid, discussion)
            self.assertIn('FINEDU_SUBAGENT', plan['system'])
            self.assertIn('备课设计', plan['system'])
            self.assertIn('练习生成', plan['system'])
            self.assertIn('作业点评', plan['system'])
            self.assertNotIn('FINEDU_SUBAGENT', plan['prompt'])
            design = start_turn(teacher, sid, 'design', '设计一节一次函数课')
            self.assertNotIn('FINEDU_SUBAGENT', teacher.plan_generation(sid, design)['system'])
            student = make_store(tmp / 'data', 'student')
            ssid = student.create_session({})['session']['id']
            coach = start_turn(student, ssid, 'coach', '讲一下一次函数')
            self.assertNotIn('FINEDU_SUBAGENT', student.plan_generation(ssid, coach)['system'])
        finally:
            shutil.rmtree(tmp, ignore_errors=True)


if __name__ == '__main__':
    unittest.main()
