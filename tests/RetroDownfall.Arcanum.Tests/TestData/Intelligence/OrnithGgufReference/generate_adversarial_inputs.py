"""Generate synthetic JSON stress inputs for reference.cpp; no benchmark data."""
import json

messages = [{"role": "system", "content": "Inspect source code and answer accurately."},
            {"role": "user", "content": "What changed in the index?"}]
tool = {"type": "function", "function": {"name": "read_file", "description": "Read a source file.",
        "parameters": {"type": "object", "properties": {"values": {"type": "array", "items": {"enum": [1] * 3000}}}}}}
cases = [{"name": "schema_array", "messages": messages, "tools": [tool]}]
tool = {"type": "function", "function": {"name": "read_file", "description": "\"\\" * 3000,
        "parameters": {"type": "object"}}}
cases.append({"name": "description_escaping", "messages": messages, "tools": [tool]})
tool = {"type": "function", "function": {"name": "read_file", "description": "Read a source file.",
        "parameters": {"type": "object"}}}
arguments = json.dumps({"values": [1] * 3000}, separators=(",", ":"))
turn = {"role": "assistant", "content": None, "tool_calls": [{"id": "call-0", "type": "function",
        "function": {"name": "read_file", "arguments": arguments}}]}
result = {"role": "tool", "tool_call_id": "call-0", "content": "complete"}
cases.append({"name": "nested_array", "messages": messages + [turn, result], "tools": [tool]})
with open("adversarial-inputs.json", "w", encoding="utf-8") as output:
    json.dump(cases, output)
