"""Build scoped work combinations from a hash-approved offline C trial."""

import argparse
from copy import deepcopy
import json
from pathlib import Path
import re
import shutil
import tempfile

from c05_package import archive, manifest, replacement, write_json
from d_capabilities import checked_path, sha, verified


FAMILIES = {
    "office": ("chat", "office", "temporary"),
    "coding": ("chat", "coding", "temporary"),
    "joint": ("chat", "office", "coding", "joint", "joint-solo", "temporary"),
    "rollback": ("chat",),
}
OFFICE = {"sheet": "mw_office_sheet", "document": "mw_office_document", "slides": "mw_office_slides"}
OFFICE_METHODS = {"sheet": ("inspect", "reconcile", "draft", "diff"),
                  "document": ("inspect", "compose", "diff"), "slides": ("inspect",)}
OFFICE_LABELS = {"sheet": "表格", "document": "报告", "slides": "简报"}
CODE = ("mw_code_workspace", "mw_code_runner", "mw_code_review")
BACKUP = ("mw_work_backup", "mw_session_backup", "mw_storage_task", "mw_project")
APPROVED_WORK_SLOTS = ("agent", "model", "gateway", "manager", "approval", "snapshot", "audit", "ledger")
CHECK_REGEX = {
    "activated": re.compile(r"activated epoch ([0-9]{1,16})"),
    "stopped": re.compile(r"stopped residual=([0-9]{1,16})"),
    "slot": re.compile(r"slot ([A-Za-z0-9_.-]{1,80}) scope [A-Za-z0-9_.-]{1,96}"),
    "profile": re.compile(r"profile ([a-z0-9-]{1,48}) sha256 ([a-f0-9]{64})"),
}


def literal(value):
    return {"type": "literal", "value": str(value)}


def data(value):
    return {"type": "data-directory", "value": value}


def resource(value, pin=None):
    result = {"type": "resource-file", "value": value}
    if pin:
        result["sha256"] = pin
    return result


def binding(profile, consumer, provider, alias, service, stream=False, required=True):
    row = profile["packages"][consumer]
    row["manifest"]["needs"][alias] = {"service": service, "required": required,
                                     "features": ["stream"] if stream else []}
    row["grants"]["call"].append(alias)
    profile["lock"]["slots"][consumer]["bindings"][alias] = provider


def add_slot(profile, slot, program, services, options, *, startup=False, writer=False, stream=False, topics=()):
    rows, slots = profile["packages"], profile["lock"]["slots"]
    workspace, executable, digest = program
    plugin = "work." + slot
    rows[slot] = {
        "manifest": {"manifest": 2, "plugin": plugin, "version": "1.0.0", "entry": executable,
                     "role": "service", "activation": "startup" if startup else "demand", "idleMs": 0,
                     "wire": [2], "features": ["stream"] if stream else [], "provides": list(services),
                     "needs": {}, "publish": [], "subscribe": list(topics)},
        "sha256": digest, "writer": writer, "options": options,
        "grants": {"provide": list(services), "call": [], "publish": [], "subscribe": list(topics)},
    }
    slots[slot] = {"plugin": plugin, "version": "1.0.0", "scope": workspace,
                   "priority": 0, "share": False, "bindings": {}}


def item(name, kind, title, summary, target, service="", grant="work.read", **extra):
    return {"id": name, "kind": kind, "title": title, "summary": summary, "target": target,
            "requires": [service] if service else [], "permission": grant, **extra}


def contributions(stage, mode, workspace, bindings, actions):
    core = stage / f"contributions-{mode}"
    core.mkdir(parents=True)
    help_text = (
        "先确认当前工作区和已登记资料，再根据交付目标选择动作。\n"
        "表格校核可比较口径并保留来源。单纯聊天、安装插件或代码修复无需运行表格工具。\n"
        "代码补丁先预览并生成独立副本。隔离构建需要已批准的合格后端。\n"
        "导出、提交、授权与安装需要独立的受信确认。\n"
    )
    guide = core / "guide.txt"
    guide.write_text(help_text, encoding="utf-8", newline="\n")
    entries = [
        item("knowledge", "page", "知识", "查找工作区当前有效的知识来源。", "knowledge", "knowledge.source@1"),
        item("resources", "page", "文件", "查看当前登记的项目资源。", "files", "resource.read@1"),
        item("artifacts", "page", "产物", "查看当前项目登记的产物版本。", "artifacts", "artifact.index@1"),
        item("settings", "page", "设置", "打开本组合有权修改的偏好。", "settings"),
        item("capabilities", "page", "能力", "查看当前可用动作。", "capabilities"),
        item("help", "page", "使用说明", "打开按需读取的能力说明。", "help"),
        item("guide", "skill", "选择正确动作", "先按目标、来源和授权选择。", "guide.txt", sha256=sha(guide)),
        item("zoom", "setting", "缩放", "调整工作台的字体大小。", "preference",
             setting={"scope": "both", "type": "integer", "min": 80, "max": 160, "default": 100}),
        item("diagnostics", "setting", "诊断采样", "关闭后停止计数。", "preference",
             setting={"scope": "both", "type": "boolean", "default": False}),
    ]
    policy_actions = []
    team_actions = []
    for alias, service, methods, family in actions:
        if alias in {"policy", "evaluation", "selection"}:
            destination = policy_actions
        elif service in {"agent.team@1", "agent.team.worker@1"}:
            destination = team_actions
        else:
            destination = entries
        for method in methods:
            destination.append(item(f"{alias}-{method}", "action", f"{family} · {method}", "核对当前项目和实际请求参数。",
                                    f"{alias}.{method}", service, "work.run"))
    path = core / "contributions.json"
    write_json(path, {"format": 1, "packageId": "mw.core", "version": "1.0.0", "entries": entries})
    packages = [{"id": "mw.core", "version": "1.0.0", "path": core.name, "sha256": sha(path)}]
    for directory, package, extension in (("strategy", "mw.policy", policy_actions),
                                          ("collaboration", "mw.collaboration", team_actions)):
        if extension:
            location = stage / f"{directory}-{mode}"
            location.mkdir()
            path = location / "contributions.json"
            write_json(path, {"format": 1, "packageId": package, "version": "1.0.0", "entries": extension})
            packages.append({"id": package, "version": "1.0.0", "path": location.name, "sha256": sha(path)})
    index = stage / f"workbench-index-{mode}.json"
    write_json(index, {"format": 1, "generation": 1, "packages": packages})
    config = stage / f"workbench-{mode}.json"
    write_json(config, {
        "format": 1, "registry": ".", "state": ".", "workspace": workspace, "projectId": workspace,
        "owner": "desktop", "coordinator": "agent", "catalogIndex": index.name, "catalogRoot": ".",
        "catalogSha256": sha(index), "permissions": ["work.read", "work.run"], "topics": [], "bindings": bindings,
    })
    return config.relative_to(stage).as_posix(), index.relative_to(stage).as_posix()


def launch_script(root, output, name, pin, win, check):
    switch = "--check-profile" if check else "--profile"
    executable = "MiaoWu.exe" if win else "./MiaoWu"
    path = root / (output + (".cmd" if win else ".sh"))
    if win:
        path.write_bytes((f'@echo off\r\ncd /d "%~dp0"\r\n{executable} {switch} {name} {pin}\r\nexit /b %errorlevel%\r\n').encode("ascii"))
    else:
        path.write_text(f'#!/bin/sh\ncd -- "$(dirname -- "$0")" || exit 1\nexec {executable} {switch} {name} {pin}\n',
                        encoding="ascii", newline="\n")
        path.chmod(0o755)


def attach_approved_work(stage, target, work_source, work_profile, inventory):
    slots = target["lock"]["slots"]
    packages = target["packages"]
    packages["local-model"] = packages.pop("model")
    slots["local-model"] = slots.pop("model")
    slots["team"]["bindings"]["localModel"] = "local-model"
    slots["knowledge"]["bindings"]["localModel"] = "local-model"

    source_packages = work_profile["packages"]
    source_slots = work_profile["lock"]["slots"]
    files = {option["value"] for name in APPROVED_WORK_SLOTS for option in source_packages[name]["options"].values()
             if option["type"] == "resource-file"}
    files.update(source_packages[name]["manifest"]["entry"] for name in APPROVED_WORK_SLOTS)
    files.update(name for name in ("libssl-1_1-x64.dll", "libcrypto-1_1-x64.dll") if name in inventory)
    for name in sorted(files):
        source = checked_path(work_source, name, inventory[name])
        destination = stage / name
        if destination.exists():
            if sha(destination) != inventory[name]:
                raise ValueError(f"Approved work file conflicts with the joint package: {name}")
        else:
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, destination)
    for name in APPROVED_WORK_SLOTS:
        packages[name] = deepcopy(source_packages[name])
        slots[name] = deepcopy(source_slots[name])

    chat = packages["chat"]
    for option in ("work", "model", "timeout-ms"):
        chat["options"][option] = deepcopy(source_packages["chat"]["options"][option])
    binding(target, "chat", "agent", "work", "work.turn@1")


def assemble(base, pin, binaries, launcher, output, family, workspace, runner=None, checks=False,
             reuse_offline_model=False, learning=False, policy_candidates=False, evaluation_fixture=None,
             policy_selection=False, approved_work=None, work_pin=None, slides_template=None, slides_pin=None):
    receipt, plain, _ = verified(base, pin, "c05-trial")
    if receipt["candidate"] != "offline-trial":
        raise ValueError("Use the approved six-slot offline chat trial")
    expected = {"desktop", "bus", "store", "agent", "chat", "model"}
    if set(plain["packages"]) != expected or set(plain["lock"]["slots"]) != expected - {"bus"}:
        raise ValueError("The base profile must contain the six approved chat slots")
    if not re.fullmatch(r"p-[0-9a-f]{32}", workspace) or output.exists() or output.is_symlink():
        raise ValueError("Select a registered project identity and a new package directory")
    if runner is not None and not runner.is_file():
        raise ValueError("Supply the approved runner configuration file")
    if bool(slides_template) != bool(slides_pin) or (slides_template and family not in {"office", "joint"}):
        raise ValueError("An office slide template requires its approved SHA-256")
    if slides_template and (slides_template.is_symlink() or not slides_template.is_file() or
                            not 0 < slides_template.stat().st_size <= 49152 or sha(slides_template) != slides_pin):
        raise ValueError("The approved slide template is missing, exceeds the transport limit, or differs from its digest")
    if bool(approved_work) != bool(work_pin) or (approved_work and family != "joint"):
        raise ValueError("The optional joint work route requires an approved F06 package and its digest")
    if approved_work:
        work_receipt, work_profile, _ = verified(approved_work, work_pin, "f06-work")
        source_slots = work_profile["lock"]["slots"]
        if (work_receipt["candidate"] != "f06-task-view" or work_receipt["platform"] != receipt["platform"] or
                work_profile["platform"] != receipt["platform"] or
                any(source_slots[name]["scope"] != workspace for name in APPROVED_WORK_SLOTS + ("chat", "tasks", "store"))):
            raise ValueError("Choose an approved F06 route for this platform and the same project")
    win = receipt["platform"] == "windows"
    suffix = ".exe" if win else ""
    profiles = {}
    details = {}
    with tempfile.TemporaryDirectory(prefix=".f20-", dir=output.parent) as temp:
        work = Path(temp) / "candidate"
        excluded = {"candidate.json", "SHA256SUMS.txt", "profile-c05-trial.json", receipt["external"]["name"],
                    "profile.sha256", "chat.sh", "chat.cmd", "README.txt"}
        shutil.copytree(base, work, ignore=lambda directory, names: excluded.intersection(names)
                        if Path(directory) == base else ())
        shutil.copy2(launcher, work / ("MiaoWu" + suffix))
        if slides_template:
            copy = work / "approved-quarter-template.pptx"
            shutil.copy2(slides_template, copy)
            if sha(copy) != slides_pin:
                raise ValueError("The approved slide template changed during packaging")

        def program(name):
            filename = name + suffix
            destination = work / filename
            shutil.copy2(binaries / filename, destination)
            return workspace, filename, sha(destination)

        program("mw_kernel")
        program("mw_process_guard")
        for slot_name, row in plain["packages"].items():
            executable = row["manifest"]["entry"]
            if not plain["platform"] == receipt["platform"]:
                raise ValueError("Base profile platform mismatch")
            if slot_name == "model" and reuse_offline_model:
                name, checksum = executable, sha(work / executable)
                if checksum != row["sha256"]:
                    raise ValueError("The approved offline model digest does not match the profile")
                (work / executable).chmod(0o755)
            else:
                _, name, checksum = program(Path(executable).stem if win else executable)
            row["manifest"]["entry"], row["sha256"] = name, checksum
        plain["lock"]["scopes"][workspace] = plain["lock"]["scopes"].pop("personal")
        for row in plain["lock"]["slots"].values():
            if row["scope"] != "personal":
                raise ValueError("This release expects a single workspace")
            row["scope"] = workspace
        for row in plain["packages"].values():
            if "workspace" in row["options"]:
                row["options"]["workspace"] = literal(workspace)
        plain["stateProfile"] = "mw-work-" + workspace[2:]

        def configured(mode):
            profile = deepcopy(plain)
            rows, slots = profile["packages"], profile["lock"]["slots"]

            if mode == "chat":
                return profile, []
            if mode == "temporary":
                _, executable, checksum = program("mw_storage_temporary")
                rows["store"]["manifest"]["entry"] = executable
                rows["store"]["sha256"] = checksum
                rows["store"]["options"] = {"mode": literal("temporary")}
                rows["store"]["writer"] = False
                profile["stateProfile"] = "mw-tmp-" + workspace[2:]
                return profile, []

            for tool in BACKUP + ("mw_storage_resource", "mw_ui_files", "mw_storage_artifact", "mw_ui_artifacts",
                                  "mw_knowledge_space", "mw_knowledge", "mw_ui_knowledge", "mw_ui_settings"):
                program(tool)
            _, executable, checksum = program("mw_storage_context")
            rows["store"]["manifest"]["entry"] = executable
            rows["store"]["sha256"] = checksum
            additions = ["session.manage@1", "session.context@1"]
            rows["store"]["manifest"]["provides"].extend(additions)
            rows["store"]["grants"]["provide"].extend(additions)
            rows["chat"]["manifest"]["activation"] = "startup"
            rows["chat"]["options"].update({"manage": literal("on"), "navigator": literal("workbench")})
            rows["chat"]["manifest"]["provides"].append("ui.chat.navigation@1")
            rows["chat"]["grants"]["provide"].append("ui.chat.navigation@1")
            binding(profile, "chat", "store", "manage", "session.manage@1")
            _, executable, checksum = program("mw_agent_local_work")
            agent = rows["agent"]
            agent["manifest"]["entry"] = executable
            agent["manifest"]["activation"] = "startup"
            agent["sha256"] = checksum
            agent["options"]["client"] = literal("chat")
            agent["manifest"]["provides"].append("work.control@1")
            agent["grants"]["provide"].append("work.control@1")
            rows["chat"]["options"]["tasks"] = literal("on")

            calls = {}
            actions = []

            def slot(name, binary, services, opts, **settings):
                add_slot(profile, name, program(binary), services, opts, **settings)

            def serve(**opts):
                return {"service": literal("on"), **{key.replace("_", "-"): value for key, value in opts.items()}}

            def need(alias, target, service, stream=False):
                calls[alias] = (target, service, stream)

            project = literal(workspace)
            reader = literal("workbench")
            slot("tasks", "mw_storage_task", ["task.read@1", "task.store@1"],
                 {"root": data("tasks"), "workspace": project, "writer": literal("agent"), "reader": literal("chat")},
                 writer=True)
            binding(profile, "agent", "tasks", "taskWrite", "task.store@1")
            binding(profile, "agent", "tasks", "taskRead", "task.read@1")
            binding(profile, "chat", "agent", "taskControl", "work.control@1")
            binding(profile, "chat", "tasks", "taskRead", "task.read@1")
            slot("resources", "mw_storage_resource", ["resource.read@1"],
                 serve(state=data("project-registry"), project=project, workspace=project, caller=reader))
            slot("artifacts", "mw_storage_artifact", ["artifact.index@1", "artifact.write@1"],
                 serve(state=data("state"), project=project, drafts=data("inbox"), workspace=project,
                       writer=reader, readers=reader), writer=True)
            slot("knowledge", "mw_knowledge_space", ["knowledge.source@1"],
                 serve(state=data("state"), authority=data("knowledge-authority"), scope=project,
                       kind=literal("knowledge"), workspace=project, reader=reader), stream=True)
            binding(profile, "knowledge", "model", "localModel", "model.chat@1", stream=True, required=False)
            if learning:
                program("mw_memory")
                slot("experience", "mw_storage_experience", ["experience.store@1"],
                     serve(state=data("experience"), sources=data("state"),
                           authority=data("knowledge-authority"), scope=project,
                           writer=literal("chat"),
                           reader=literal("policy" if policy_candidates else "workbench")), writer=True)
                rows["chat"]["options"]["experience"] = literal("on")
                binding(profile, "chat", "experience", "experience", "experience.store@1")
            if policy_candidates:
                service_names = ["policy.candidate@1"]
                policy_options = {"reader": reader, "scope": project}
                if policy_selection:
                    service_names.append("policy.evidence@1")
                    policy_options["verify"] = literal("on")
                slot("policy", "mw_policy_candidate", service_names, policy_options, startup=True)
                binding(profile, "policy", "experience", "experience", "experience.store@1")
                need("policy", "policy", "policy.candidate@1")
                actions.append(("policy", "policy.candidate@1", ("build", "diff"), "候选策略"))
            if evaluation_fixture:
                fixture = work / "evaluation-fixture.json"
                shutil.copy2(evaluation_fixture, fixture)
                slot("evaluation", "mw_evaluation_runner", ["evaluation.run@1"],
                     serve(fixture=resource(fixture.name, sha(fixture)), pin=literal(sha(fixture)), scope=project,
                           reports=data("evaluation-reports"), writer=reader, reader=reader), writer=True)
                need("evaluation", "evaluation", "evaluation.run@1")
                actions.append(("evaluation", "evaluation.run@1", ("start", "status", "cancel"), "策略评价"))
                if policy_selection:
                    slot("selection", "mw_policy_selection", ["policy.select@1"],
                         serve(state=data("policy-state"), reports=data("evaluation-reports"),
                               fixture=resource(fixture.name, sha(fixture)), pin=literal(sha(fixture)), scope=project,
                               owner=reader, runner=reader), writer=True)
                    binding(profile, "selection", "policy", "candidate", "policy.evidence@1")
                    need("selection", "selection", "policy.select@1")
                    actions.append(("selection", "policy.select@1",
                                    ("status", "trial", "promote", "pin", "resolve", "rollback", "stop", "backup", "restore"),
                                    "策略试用"))
            for alias, target, service in (("chat", "chat", "ui.chat.navigation@1"),
                                           ("sessions", "store", "session.manage@1"),
                                           ("files", "resources", "resource.read@1"),
                                           ("knowledge", "knowledge", "knowledge.source@1"),
                                           ("artifacts", "artifacts", "artifact.index@1")):
                need(alias, target, service)
            if mode in ("office", "joint", "joint-solo"):
                for alias, exe in OFFICE.items():
                    service = "office." + alias + "@1"
                    options = serve(inbox=data("inbox"), workspace=project, caller=reader)
                    methods = OFFICE_METHODS[alias]
                    if alias == "slides" and slides_template:
                        options["template-sha256"] = literal(slides_pin)
                        methods += ("compose",)
                    slot(alias, exe, [service], options)
                    need(alias, alias, service)
                    actions.append((alias, service, methods, OFFICE_LABELS[alias]))
                need("delivery", "artifacts", "artifact.write@1")
                actions.append(("delivery", "artifact.write@1", ("register",), "登记产物"))
            if mode in ("coding", "joint", "joint-solo"):
                for binary in CODE:
                    program(binary)
                slot("code", "mw_code_workspace", ["code.source@1", "code.patch@1"],
                     serve(state=data("project-registry"), project=project, copies=data("copies"),
                           workspace=project, reader=reader, writer=reader))
                choice = work / "runner.json"
                if runner is not None:
                    shutil.copy2(runner, choice)
                else:
                    write_json(choice, {"format": 1})
                slot("runner", "mw_code_runner", ["code.runner@1"],
                     serve(copies=data("copies"), output=data("runs"), config=resource("runner.json", sha(choice)),
                           digest=literal(sha(choice)), workspace=project, coordinator=reader))
                slot("review", "mw_code_review", ["code.review@1"],
                     serve(state=data("project-registry"), project=project, copies=data("copies"), runs=data("runs"),
                           ledger=data("review"), toolchain=literal(sha(choice)), git=literal("disabled"),
                           branch=literal("miaowu-review-local"), workspace=project, coordinator=reader))
                for alias, target, service, methods in (
                    ("source", "code", "code.source@1", ("describe", "search", "status")),
                    ("patch", "code", "code.patch@1", ("preview", "copy")),
                    ("runner", "runner", "code.runner@1", ("probe", "run")),
                    ("review", "review", "code.review@1", ("inspect",)),
                ):
                    need(alias, target, service)
                    actions.append((alias, service, methods, "编码"))
            if mode == "joint":
                actors = (("worker", "助手 A"), ("workerb", "助手 B"), ("workerc", "助手 C"))
                config = work / "team.json"
                write_json(config, {"workspace": workspace, "coordinator": "workbench", "reader": "workbench",
                    "workers": [name for name, _ in actors], "grants": {"models": ["local"], "skills": ["verify"],
                    "actions": ["delegate", "revoke", "communicate", "respond"], "resources": {}},
                    "modelAliases": {"local": "localModel"}, "skillText": {"verify": "Review checked evidence."}})
                slot("team", "mw_agent_team", ["agent.team@1"],
                     serve(config=resource("team.json", sha(config)), state=data("teams"), view=literal("on")),
                     stream=True, writer=True)
                binding(profile, "team", "model", "localModel", "model.chat@1", stream=True)
                need("team", "team", "agent.team@1")
                actions.append(("team", "agent.team@1",
                                ("open", "autoPlan", "delegate", "revoke", "graph", "respond", "show", "conversation",
                                 "selectAnswerer", "finalize", "stop"),
                                "协作"))
                for actor, title in actors:
                    # The team's leases name the caller instance, which must match this startup slot.
                    slot(actor, "mw_team_actor", ["agent.team.worker@1"], {"workspace": project, "owner": reader}, startup=True)
                    binding(profile, actor, "team", "team", "agent.team@1")
                    need(actor, actor, "agent.team.worker@1")
                    actions.append((actor, "agent.team.worker@1",
                                    ("answer", "delegate", "link", "send", "conversation", "saveDraft", "reviewDraft", "propose"),
                                    title))
            declared = {alias: target[1] for alias, target in calls.items()}
            configuration, index = contributions(work, mode, workspace, declared, actions)
            slot("workbench", "mw_ui_workbench", ["ui.workbench@1", "work.actions@1", "work.skills@1"],
                 serve(config=resource(configuration, sha(work / configuration)), state=data("state"),
                       registry=data("project-registry"), catalog_index=resource(index, sha(work / index))), startup=True)
            for alias, target in calls.items():
                binding(profile, "workbench", target[0], alias, target[1], stream=target[2])
            return profile, [row[0] for row in actions]

        for mode in FAMILIES[family]:
            profile, actions = configured(mode)
            name = f"f20-{mode}"
            path = work / f"profile-{name}.json"
            write_json(path, profile)
            profiles[name] = sha(path)
            details[mode] = {"slots": sorted(profile["packages"]), "actions": sorted(set(actions)),
                             "stateProfile": profile["stateProfile"]}
            launch_script(work, f"run-{mode}", name, profiles[name], win, False)
            if checks:
                _, executable, _ = program("c05_model_fixture")
                check = replacement(profile, "model", executable, "model.c05.fixture", work / executable)
                check["mode"] = "check"
                check_name = name + "-check"
                destination = work / f"profile-{check_name}.json"
                write_json(destination, check)
                profiles[check_name] = sha(destination)
                launch_script(work, f"check-{mode}", check_name, profiles[check_name], win, True)
            if mode == "joint" and approved_work:
                name = "f20-joint-approved"
                attach_approved_work(work, profile, approved_work, work_profile, work_receipt["programs_and_resources"])
                path = work / f"profile-{name}.json"
                write_json(path, profile)
                profiles[name] = sha(path)
                details["joint-approved"] = {"slots": sorted(profile["packages"]), "actions": sorted(set(actions)),
                                             "stateProfile": profile["stateProfile"]}
                launch_script(work, "run-joint-approved", name, profiles[name], win, False)

        combinations = {"format": 1, "projectId": workspace, "family": family,
                        "offlineModelFromApprovedBase": reuse_offline_model, "learning": learning,
                        "policyCandidates": policy_candidates, "evaluation": evaluation_fixture is not None,
                        "policySelection": policy_selection, "profiles": profiles, "combinations": details}
        if approved_work:
            combinations["approvedWorkSha256"] = work_pin
        if slides_template:
            combinations["approvedSlidesTemplateSha256"] = slides_pin
        write_json(work / "combinations.json", combinations)
        readme = (
            "喵悟工作组合\n\n"
            "先在原聊天页验证现有会话。启动脚本绑定对应配置摘要。\n"
            "办公、编码或联合脚本开启同一项目的数据空间。联合单人脚本停用协作。\n"
            "回到 run-chat 使用原聊天；独立回退包采用同一项目 ID 和数据空间。\n"
            "项目目录原始资料由工作台登记选择。能力页只列当前启用和获准的动作。\n"
            "工作台顶部可查找动作。打开动作后输入该插件要求的 JSON 参数，执行前确认。\n"
            "源文件由用户选择。将批准处理的副本放入当前配置的数据空间 inbox 后校核。\n"
            "知识来源可在 mw_ui_knowledge 中登记、更正或撤销。提供项目的 state、knowledge-authority 目录和项目 ID。\n"
            "合格隔离运行器需要本地受信配置。缺合格后端时保留补丁预览和导出。\n"
            "工作台帮助可按需阅读技能。临时脚本使用独立内存会话和独立数据空间。\n"
            "离线聊天权重按 candidate.json 的外置品摘要校验后，放到启动器所在目录。\n"
        )
        if family in ("coding", "joint"):
            readme += ("独立复核工具 mw_code_review 的 apply 只交付副本。merge 需要单独确认，将一份通过测试的文件写回原项目。\n"
                       "先关闭其他写入者。原文件或测试回执变化后须重新复核。没有合格的隔离测试时仅可导出补丁。\n")
        if family in ("office", "joint"):
            readme += "表格校核后核对退货位置，生成草稿时选择总额或净额并确认。\n"
        if approved_work:
            readme += "run-joint-approved 使用本项目已核对的模型路由、独立审批和快照。普通联合脚本保留本机离线模型。\n"
        if slides_template:
            readme += "approved-quarter-template.pptx 是组包时批准的简报模板，组装请求需使用其摘要。\n"
        (work / "README-F20.txt").write_text(readme, encoding="utf-8", newline="\n")
        launch_script(work, "run-rollback", "f20-chat", profiles["f20-chat"], win, False)
        manifest(work, receipt["platform"], "f20-" + family, plain, profiles)
        work.rename(output)
    return receipt["platform"]


def scrub(source, output):
    if output.exists() or output.is_symlink():
        raise ValueError("Choose a new diagnostic output")
    result = []
    for line in source.read_text(encoding="utf-8", errors="replace").splitlines():
        for topic, rule in CHECK_REGEX.items():
            match = rule.fullmatch(line)
            if match:
                result.append(topic + " " + " ".join(match.groups()))
                break
    with output.open("x", encoding="utf-8", newline="\n") as stream:
        stream.write("\n".join(result) + "\n")


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    commands = cli.add_subparsers(dest="mode", required=True)
    package = commands.add_parser("package")
    for name in ("base", "binaries", "launcher", "output"):
        package.add_argument(name, type=Path)
    package.add_argument("--approve", required=True)
    package.add_argument("--project", required=True)
    package.add_argument("--family", required=True, choices=FAMILIES)
    package.add_argument("--runner-config", type=Path)
    package.add_argument("--checks", action="store_true")
    package.add_argument("--reuse-offline-model", action="store_true",
                         help="Keep the offline model executable pinned by the approved base")
    package.add_argument("--learning", action="store_true",
                         help="Add the optional project experience service. Collection starts disabled.")
    package.add_argument("--policy-candidates", action="store_true",
                         help="Enable read-only policy proposals with optional project learning.")
    package.add_argument("--evaluation-fixture", type=Path,
                         help="Include a fixed offline evaluation data set and report service.")
    package.add_argument("--policy-selection", action="store_true",
                         help="Add user-approved project policy trial, rollback and recovery.")
    package.add_argument("--approved-work", type=Path, help="Include the approved same-project F06 route in joint.")
    package.add_argument("--approve-work", help="Approved SHA-256 of the F06 candidate.json.")
    package.add_argument("--slides-template", type=Path, help="Include a reviewed PPTX template for the office combination.")
    package.add_argument("--approve-slides-template", help="Approved SHA-256 of the PPTX template.")
    package.add_argument("--archive", type=Path)
    redact = commands.add_parser("redact")
    redact.add_argument("input", type=Path)
    redact.add_argument("output", type=Path)
    args = cli.parse_args()
    try:
        if args.mode == "redact":
            scrub(args.input, args.output)
            return
        if args.archive and (args.archive.exists() or args.archive.is_symlink()):
            raise ValueError("Choose a new archive path")
        if args.policy_candidates and not args.learning:
            raise ValueError("Policy candidates require the optional experience service")
        if args.evaluation_fixture and (not args.policy_candidates or not args.evaluation_fixture.is_file() or
                                        args.evaluation_fixture.is_symlink()):
            raise ValueError("Evaluation requires policy candidates and a local fixture")
        if args.policy_selection and not args.evaluation_fixture:
            raise ValueError("Policy selection requires an approved evaluation fixture")
        platform = assemble(args.base.resolve(strict=True), args.approve, args.binaries.resolve(strict=True),
                            args.launcher.resolve(strict=True), args.output, args.family, args.project,
                            args.runner_config, args.checks, args.reuse_offline_model, args.learning,
                            args.policy_candidates, args.evaluation_fixture, args.policy_selection,
                            args.approved_work.resolve(strict=True) if args.approved_work else None, args.approve_work,
                            args.slides_template, args.approve_slides_template)
        if args.archive:
            archive(args.output, args.archive, platform)
    except (OSError, ValueError, KeyError) as error:
        cli.error(str(error))


if __name__ == "__main__":
    main()
