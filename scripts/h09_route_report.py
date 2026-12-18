"""Generate a capability inventory without loading credentials or contacting providers."""
import argparse
import json
from pathlib import Path
import re

from d_provider_presets import ROOT, load

CASES={
    "deepseek":("chat-completions","two-rounds","terminal","local-tool-proposal"),
    "opencode.go":("chat-completions","two-rounds","terminal"),
    "xiaomi.mimo":("chat-completions","two-rounds","terminal"),
    "openai.responses":("responses","two-rounds","terminal","cancel"),
    "anthropic.messages":("messages","two-rounds","terminal","cancel"),
    "minimax":("reference",),
    "kimi":("reference",),
    "glm":("reference",),
}
PROTOCOL_TESTS={"chat-completions":"sseTransport","responses":"responsesTransport","messages":"messagesTransport"}


def passed(log,case):
    if log is None or not log.is_file():
        return False
    data=log.read_text(encoding="utf-8",errors="replace")
    return bool(re.search(r"^PASS\s+: ModelTest::"+re.escape(case)+r"\(",data,re.M)) and not re.search(r"^FAIL",data,re.M)


def main():
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--protocol-log",type=Path)
    cli.add_argument("--deepseek-live",type=Path)
    cli.add_argument("--deepseek-plan",type=Path)
    args=cli.parse_args()
    rows=[]
    for provider,claims in CASES.items():
        configured=load(ROOT/(provider+".json"))
        protocol=claims[0]
        chat=provider=="deepseek" and passed(args.deepseek_live,"sseTransport")
        plan=provider=="deepseek" and passed(args.deepseek_plan,"planOnline")
        details={"twoTurns":"live" if chat else "unverified","terminal":"live" if chat else "unverified",
                 "cancellation":"fixture" if passed(args.protocol_log,PROTOCOL_TESTS.get(protocol,"none")) or chat else "unverified",
                 "toolProposal":"live" if plan else "unverified","image":"unverified","cache":"unverified"}
        rows.append({"id":provider,"revision":configured["revision"],"protocol":protocol,
                     "presetStatus":configured["status"],"evidence":details,
                     "credentialsInReport":False})
    print(json.dumps({"format":1,"providers":rows},ensure_ascii=True,sort_keys=True,indent=2))


if __name__=="__main__":
    main()
