from copy import deepcopy
from importlib.util import module_from_spec, spec_from_file_location
import json
from pathlib import Path
import tempfile
import unittest


spec = spec_from_file_location("inputs", Path(__file__).with_name("module-input.py"))
inputs = module_from_spec(spec)
spec.loader.exec_module(inputs)


class ModuleInputTests(unittest.TestCase):
    def setUp(self):
        self.directory = inputs.ROOT / "contract"
        self.layout = inputs.load(self.directory / "routing.json")
        self.groups = inputs.operation_files(inputs.ROOT, self.layout)

    def test_committed_operations_are_derived_from_source(self):
        inputs.assert_operation_files(inputs.ROOT / "scripts/contract/operations", self.groups)
        actual = inputs.compose(inputs.locked_documents(self.directory, self.groups))
        self.assertNotIn("../shared.json", json.dumps(actual))
        self.assertNotIn("/api/{path}", actual["paths"])

    def test_changed_shared_definition_fails_to_compose(self):
        docs = deepcopy(inputs.locked_documents(self.directory, self.groups))
        signatures = {}
        for name, view in docs.items():
            for key, schema in view["components"]["schemas"].items():
                if key in signatures:
                    schema["description"] = "Changed shared definition"
                    with self.assertRaisesRegex(inputs.ContractError, "conflicting locked definition"):
                        inputs.compose(docs)
                    return
                signatures[key] = name
        self.fail("Fixture has no shared types")

    def test_fallback_rejected(self):
        with self.assertRaises(inputs.ContractError):
            inputs.route_module(self.layout, "/api/{path}")

    def test_shared_types_have_one_tracked_definition(self):
        types = inputs.tracked_shared(self.directory)["components"]["schemas"]
        self.assertIn("StringApiResponse", types)
        for name in self.groups:
            doc = inputs.load(self.directory / "modules" / f"{name}.json")
            self.assertTrue(types.keys().isdisjoint(doc["components"].get("schemas", {})), name)

    def test_operation_omission_and_stale_operation_fail(self):
        with tempfile.TemporaryDirectory() as temporary:
            location = Path(temporary)
            for name, group in self.groups.items():
                inputs.save(location / f"{name}.json", group)
            name = next(iter(self.groups))
            record = deepcopy(self.groups[name])
            omitted = record["operations"].pop()
            inputs.save(location / f"{name}.json", record)
            with self.assertRaisesRegex(inputs.ContractError, "differ from HTTP declarations"):
                inputs.assert_operation_files(location, self.groups)
            record["operations"].append({**omitted, "path": "/api/v1/stale"})
            inputs.save(location / f"{name}.json", record)
            with self.assertRaisesRegex(inputs.ContractError, "differ from HTTP declarations"):
                inputs.assert_operation_files(location, self.groups)


if __name__ == "__main__":
    unittest.main()
