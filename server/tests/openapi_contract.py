"""Fail CI on malformed YAML, duplicate keys and broken local references."""
from pathlib import Path
import re
import yaml

class UniqueLoader(yaml.SafeLoader):
    def construct_mapping(self, node, deep=False):
        result = {}
        for key_node, value_node in node.value:
            key = self.construct_object(key_node, deep=deep)
            if key in result:
                raise ValueError(f"Duplicate YAML key {key!r} at line {key_node.start_mark.line+1}")
            result[key] = self.construct_object(value_node, deep=deep)
        return result

document = yaml.load((Path(__file__).resolve().parents[2] / "protocol/openapi.yaml").read_text(encoding="utf-8"),
                     Loader=UniqueLoader)
assert document["openapi"] == "3.1.0"
assert set(document) == {"openapi", "info", "servers", "paths", "components"}
assert all(path.startswith("/") for path in document["paths"])
assert set(document["components"]) == {"schemas", "parameters", "securitySchemes"}
operations = set()
def resolve(ref):
    assert ref.startswith("#/"), ref
    value = document
    for part in ref[2:].split("/"):
        value = value[part.replace("~1", "/").replace("~0", "~")]
    return value

def visit(node):
    if isinstance(node, dict):
        if "$ref" in node:
            resolve(node["$ref"])
        if "pattern" in node:
            re.compile(node["pattern"])
        if "operationId" in node:
            assert node["operationId"] not in operations, node["operationId"]
            operations.add(node["operationId"])
        for value in node.values():
            visit(value)
    elif isinstance(node, list):
        for value in node:
            visit(value)
visit(document)
for path,item in document["paths"].items():
    assert isinstance(item,dict), path
    for method,operation in item.items():
        if method not in {"get","put","post","delete","patch","head","options","trace"}:
            continue
        assert operation.get("responses"), (path,method)
        parameters=[*item.get("parameters",[]),*operation.get("parameters",[])]
        parameters=[resolve(p["$ref"]) if "$ref" in p else p for p in parameters]
        assert set(re.findall(r"\{([^{}]+)\}",path)) == {
            p["name"] for p in parameters if p.get("in")=="path" and p.get("required") is True
        },(path,method)
assert document["paths"]["/api/v1/account/register"]["put"]["security"] == [{"PlayerBearer": []}]
assert document["components"]["schemas"]["PublicationJob"]["properties"]["rightsVersion"]["enum"] == [0,1]
print(f"OpenAPI YAML, {len(document['paths'])} paths, local references and operation identities validated.")
