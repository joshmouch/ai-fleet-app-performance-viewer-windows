"""Check that one loopback viewer port admits only one collector."""

from collections import deque
from contextlib import ExitStack
from http.client import HTTPConnection
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import os
from pathlib import Path
import socket
import subprocess
import sys
import tempfile
from threading import Thread
import time


def probe_collector(observer_port, stop):
    with socket.socket(type=socket.SOCK_DGRAM) as observer:
        observer.sendto(str(os.getpid()).encode(), ("127.0.0.1", observer_port))
    deadline = time.monotonic() + 35
    while time.monotonic() < deadline and not stop.exists():
        time.sleep(0.05)


def free_port():
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        return listener.getsockname()[1]


def wait_for_viewer(port, process, log):
    deadline = time.monotonic() + 12
    while time.monotonic() < deadline and process.poll() is None:
        connection = HTTPConnection("127.0.0.1", port, timeout=1)
        try:
            connection.request("GET", "/api/windows")
            response = connection.getresponse()
            response.read()
            if response.status == 200:
                return
        except OSError:
            pass
        finally:
            connection.close()
        time.sleep(0.1)
    raise AssertionError("".join(log.copy()))


def stop_process(process):
    if process.poll() is None:
        process.terminate()
        process.wait(timeout=5)


def check_validation_api(port):
    connection = HTTPConnection("127.0.0.1", port, timeout=5)
    try:
        connection.request("GET", "/api/validation")
        response = connection.getresponse()
        assert response.status == 200
        providers = {provider["id"] for provider in json.load(response)}
        assert {
            "resource-monitor-disk", "resource-monitor-cpu", "resource-monitor-average-cpu",
            "task-manager-processes", "task-manager-details", "windows-process-timing",
            "clickstack-host", "clickstack-processes",
        } <= providers
        for source in ("clickstack-host", "clickstack-processes"):
            connection.request("POST", "/api/validation/" + source, body="")
            response = connection.getresponse()
            assert response.status == 200
            report = json.load(response)
            assert report["provider"] == source and not report["results"] and report["verdict"] == 0
            assert report["issue"] == 2 and report["checkedAt"], report
        connection.request("POST", "/api/validation/clickstack-fixture", body="")
        response = connection.getresponse()
        assert response.status == 200
        report = json.load(response)
        assert report["issue"] is None and report["verdict"] == 1, report
        result, = report["results"]
        assert result["reference"] == 12.5 and result["referenceIsLowerBound"] and result["viewer"] is None
        assert "Excluded 1 invalid or conflicting CPU series" in report["detail"]
        connection.request("POST", "/api/validation/unknown", body="")
        response = connection.getresponse()
        assert response.status == 404
        response.read()
    finally:
        connection.close()


class ClickStackFixture(BaseHTTPRequestHandler):
    def do_POST(self):
        assert "param_environment=fixture%2Fwindows" in self.path
        assert "param_metric=process.cpu.utilization" in self.path
        query = self.rfile.read(int(self.headers["Content-Length"])).decode()
        assert "ai_fleet.environment_id" in query
        point = {"End": 1760000000000, "Host": "fixture", "Executable": "fixture",
                 "Birth": "1", "State": "user", "Variants": 1}
        records = [dict(point, Pid="1", ReportedValue=.125), dict(point, Pid="2", ReportedValue=-.003)]
        payload = ("\n".join(map(json.dumps, records)) + "\n").encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, *args):
        pass


def exercise(executable):
    with tempfile.TemporaryDirectory() as directory, ExitStack() as cleanup:
        root = Path(directory)
        observer = cleanup.enter_context(socket.socket(type=socket.SOCK_DGRAM))
        observer.bind(("127.0.0.1", 0))
        observer.settimeout(3)
        telemetry = cleanup.enter_context(HTTPServer(("127.0.0.1", 0), ClickStackFixture))
        telemetry_worker = Thread(target=telemetry.serve_forever, daemon=True)
        telemetry_worker.start()
        cleanup.callback(telemetry_worker.join)
        cleanup.callback(telemetry.shutdown)
        port = free_port()
        env = dict(os.environ, ViewerPort=str(port), Logging__EventLog__LogLevel__Default="None",
                   Validation__SettingsFile=str(root / "appsettings.json"),
                   Validation__ClickStack__0__Id="clickstack-fixture", Validation__ClickStack__0__Mode="processes",
                   Validation__ClickStack__0__Name="ClickStack fixture", Validation__ClickStack__0__Environment="fixture/windows",
                   Validation__ClickStack__0__Endpoint=f"http://127.0.0.1:{telemetry.server_port}/",
                   Sources__0__Name="Probe",
                   Sources__0__Command=sys.executable, Sources__0__Arguments__0=__file__,
                   Sources__0__Arguments__1="--probe-collector",
                   Sources__0__Arguments__2=str(observer.getsockname()[1]))

        def start(name):
            stop = root / f"{name}.stop"
            log = deque(maxlen=64)
            process = subprocess.Popen([str(executable)], cwd=executable.parent,
                                       env=dict(env, Sources__0__Arguments__3=str(stop)),
                                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                       encoding="utf-8", errors="replace")

            def read_log():
                with process.stdout:
                    for line in process.stdout:
                        log.append(line)

            reader = Thread(target=read_log, daemon=True)
            reader.start()
            cleanup.callback(reader.join, 5)
            cleanup.callback(stop_process, process)
            cleanup.callback(stop.touch)
            return process, log, stop

        first, first_log, first_stop = start("owner")
        wait_for_viewer(port, first, first_log)
        check_validation_api(port)
        first_collector = int(observer.recv(32))
        second, second_log, _ = start("contender")
        assert second.wait(timeout=12) != 0, "".join(second_log.copy())
        observer.settimeout(0.2)
        try:
            contender_collector = int(observer.recv(32))
        except TimeoutError:
            pass
        else:
            raise AssertionError(f"The contender started collector {contender_collector} while {first_collector} was running.")

        first_stop.touch()
        stop_process(first)
        third, third_log, _ = start("successor")
        wait_for_viewer(port, third, third_log)
        observer.settimeout(3)
        assert int(observer.recv(32)) != first_collector
    print("One collector owned the running port, the contender started none, and the successor resumed collection.")


if __name__ == "__main__":
    if sys.argv[1] == "--probe-collector":
        probe_collector(int(sys.argv[2]), Path(sys.argv[3]))
    else:
        exercise(Path(sys.argv[1]).resolve())
