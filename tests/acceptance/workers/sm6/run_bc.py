"""Run SM-6 B, C, D and E against isolated Compose projects."""
import json
import time
from datetime import datetime
from uuid import UUID

from run import (
    CAMPAIGN_RUNNING, COMPLETED, EMAIL_ADDRESS, IN_PROGRESS, SENT, UNKNOWN, WAITING, check_active_lease, check_attempt,
    check_transition_numbers, delivery, journal, marker, new_campaign, read_json, require, run_stand, save, wait_for,
)


def snapshot(stand, campaign_id, folder, name):
    state = stand.snapshot(campaign_id)
    save(folder / f"{name}.json", state)
    return state


def process(stand, worker):
    value = stand.command(["docker", "inspect", "--format", "{{.Id}} {{json .State}}", worker])
    container_id, state = value.split(" ", 1)
    return {"container_id": container_id, "worker": worker, "state": json.loads(state)}


def same_state(before, after):
    for key in ("deliveries", "journal", "campaign_status"):
        require(before[key] == after[key], f"{key} changed while no write was expected")


def assert_journal(state, delivery_id, transitions, workers):
    require(journal(state) == transitions, "Unexpected status journal")
    require(all(row["delivery_id"] == delivery_id for row in state["journal"])
            and [row["worker_id"] for row in state["journal"]] == workers,
            "Unexpected delivery or Worker in the journal")
    check_transition_numbers(state)


def journal_gaps(stand, campaign_id):
    return json.loads(stand.sql(f"""
        SELECT json_build_object(
            'gap_deliveries', count(*) FILTER (WHERE coalesce(j.max_no, 0) <> d.transition_count
                OR coalesce(j.numbered, 0) <> d.transition_count),
            'missing_transitions', coalesce(sum(d.transition_count - coalesce(j.numbered, 0))
                FILTER (WHERE coalesce(j.max_no, 0) <> d.transition_count
                    OR coalesce(j.numbered, 0) <> d.transition_count), 0))
        FROM deliveries d
        LEFT JOIN (
            SELECT delivery_id, max(transition_no) AS max_no, count(DISTINCT transition_no) AS numbered
            FROM delivery_status_journal WHERE transition_no IS NOT NULL GROUP BY delivery_id
        ) j ON j.delivery_id = d.id
        WHERE d.campaign_id = '{campaign_id}'
    """))


def run_b_c(stand, report):
    control = stand.output / "control"
    original_folder = control / "worker-loss"
    recovery_folder = control / "recovery"
    stale_folder = control / "stale-result"
    for folder in (original_folder, recovery_folder, stale_folder):
        folder.mkdir()
        (folder / "allow-attempt-1").touch()

    report["current_case"] = "B"
    campaign_id = new_campaign(stand, "SM-6 B and C", "Worker loss and stale lease")
    report["campaign_id"] = str(campaign_id)

    original_worker = stand.start_probe("worker-loss", "-d")
    accepted = marker(original_folder, 1, "finished")
    held = snapshot(stand, campaign_id, original_folder, "result-held")
    original_row = delivery(held)
    delivery_id = original_row["id"]
    check_attempt(accepted, delivery_id, 1, "accepted")
    check_active_lease(held, original_worker)
    expiry = datetime.fromisoformat(original_row["lock_expires_at"])
    transitions = [(WAITING, IN_PROGRESS, None)]
    workers = [original_worker]
    assert_journal(held, delivery_id, transitions, workers)

    stand.command(["docker", "kill", "--signal", "SIGKILL", original_worker])
    killed = process(stand, original_worker)
    save(original_folder / "killed.json", killed)
    require(not killed["state"]["Running"] and killed["state"]["ExitCode"] == 137
            and not killed["state"]["OOMKilled"], "Original Worker did not exit after SIGKILL")

    successor = stand.start_probe("recovery", "-d")
    first_pass_path = recovery_folder / "first-recovery-pass.json"
    first_pass = wait_for(lambda: read_json(first_pass_path) if first_pass_path.exists() else None,
                          "Successor's first completed recovery pass")
    before_expiry = snapshot(stand, campaign_id, original_folder, "killed-before-expiry")
    require(first_pass == {"released": 0}, "Successor recovered a delivery on its first pass")
    check_active_lease(before_expiry, original_worker)
    same_state(held, before_expiry)

    captured = read_json(original_folder / "captured-delivery.json")
    require(captured["Id"] == delivery_id and captured["CampaignId"] == str(campaign_id)
            and captured["WorkerId"] == original_worker and captured["DeliveryStatus"] == IN_PROGRESS
            and datetime.fromisoformat(captured["LockExpiresAt"].replace("Z", "+00:00")) == expiry
            and captured["ContactId"] == original_row["contact_id"] == stand.contact_id
            and captured["Channel"] == original_row["channel"] == "email"
            and captured["AddressSnapshot"] == original_row["address_snapshot"] == EMAIL_ADDRESS,
            "Original Worker snapshot does not match the original delivery and lease")

    def recovered_waiting():
        state = stand.snapshot(campaign_id)
        return state if delivery(state)["delivery_status"] == WAITING and len(state["journal"]) >= 2 else None

    recovered = wait_for(recovered_waiting, "Waiting delivery with recovery journal")
    save(recovery_folder / "waiting.json", recovered)
    row = delivery(recovered)
    require(recovered["campaign_status"] == CAMPAIGN_RUNNING and row["id"] == delivery_id
            and row["worker_id"] is None and row["lock_expires_at"] is None and row["completed_at"] is None,
            "Recovery did not release the original delivery")
    # Аварийная остановка после регистрации: восстановление учитывает одну неопределённость.
    require(row["attempt_count"] == 1 and row["unknown_count"] == 1 and row["outcome_count"] == 1,
            "Recovery did not account the registered attempt after SIGKILL")
    transitions.append((IN_PROGRESS, WAITING, None))
    workers.append(None)
    assert_journal(recovered, delivery_id, transitions, workers)
    require(datetime.fromisoformat(recovered["db_now"]) >= expiry
            and datetime.fromisoformat(row["updated_at"]) >= expiry
            and datetime.fromisoformat(recovered["journal"][-1]["occurred_at"]) >= expiry,
            "Recovery occurred before expiry")

    (recovery_folder / "allow-recapture").touch()
    check_attempt(marker(recovery_folder, 1, "finished"), delivery_id, 1, "accepted")
    before_stale = snapshot(stand, campaign_id, recovery_folder, "recaptured-before-stale")
    check_active_lease(before_stale, successor)
    successor_row = delivery(before_stale)
    require(successor_row["id"] == delivery_id
            and datetime.fromisoformat(successor_row["lock_expires_at"]) > expiry,
            "Successor did not acquire a fresh lease for the original delivery")
    require(successor_row["attempt_count"] == 2, "Successor did not register the second attempt")
    transitions.append((WAITING, IN_PROGRESS, None))
    workers.append(successor)
    assert_journal(before_stale, delivery_id, transitions, workers)
    report["cases"]["B"] = {"result": "passed", "killed_exit_code": 137, "expired": True,
                            "released_before_expiry": first_pass["released"],
                            "recovered_status": "Waiting", "unknown_count": 1, "recaptured_by": successor}
    print("PASS B: Worker killed, PostgreSQL lease expired, delivery recovered and recaptured", flush=True)

    report["current_case"] = "C"
    stale_worker = stand.start_probe("stale-result", "-d", "-e",
                                     "STALE_FILE=/control/worker-loss/captured-delivery.json")
    stand.command(["docker", "wait", stale_worker], timeout=40)
    stale_process = process(stand, stale_worker)
    save(stale_folder / "process.json", stale_process)
    after_stale = snapshot(stand, campaign_id, stale_folder, "after")
    exit_code = stale_process["state"]["ExitCode"]
    require(exit_code == 0, f"One-shot stale Worker exited with code {exit_code}")
    require(not stale_process["state"]["Running"]
            and stale_process["container_id"] != killed["container_id"],
            "Stale snapshot was not processed by a separate one-shot Worker process")
    processing = read_json(stale_folder / "processing.json")
    require(processing["deliveryId"] == delivery_id and processing["outcome"] == "StaleResult",
            "ProcessAsync did not reject the stale lease before the operator call")
    # Регистрация отклонена до HTTP: оператор не вызывался, UPDATE не выполнялся.
    require(processing["affectedRows"] == [], "Stale worker executed a delivery UPDATE without a confirmed right")
    require(not list(stale_folder.glob("attempt-*.json")), "Stale worker called the operator without a confirmed right")
    check_active_lease(after_stale, successor)
    same_state(before_stale, after_stale)

    (recovery_folder / "allow-result").touch()
    transitions.append((IN_PROGRESS, SENT, "AcceptedByProvider"))
    workers.append(successor)

    def completed():
        state = stand.snapshot(campaign_id)
        return state if state["campaign_status"] == COMPLETED and journal(state) == transitions else None

    wait_for(completed, "Campaign completion and terminal journal entry after release of the successor's result")
    report["worker_runtime"] = stand.command(["docker", "exec", successor, "dotnet", "--list-runtimes"])
    stand.command(["docker", "stop", "--time", "10", successor])
    final = snapshot(stand, campaign_id, recovery_folder, "final")
    final_row = delivery(final)
    require(final["campaign_status"] == COMPLETED and final_row["id"] == delivery_id
            and final_row["delivery_status"] == SENT and final_row["completed_at"] is not None
            and final_row["worker_id"] is None and final_row["lock_expires_at"] is None,
            "Unexpected terminal delivery")
    require(final_row["attempt_count"] == 2 and final_row["unknown_count"] == 1 and final_row["outcome_count"] == 2,
            "Unexpected attempt counters after recovery and retry")
    assert_journal(final, delivery_id, transitions, workers)
    require(journal_gaps(stand, campaign_id) == {"gap_deliveries": 0, "missing_transitions": 0},
            "Journal gaps after clean recovery")
    for folder in (original_folder, recovery_folder):
        require({path.name for path in folder.glob("attempt-*.json")}
                == {"attempt-1-entered.json", "attempt-1-finished.json"},
                f"Unexpected operator attempts in {folder.name}")
    report["cases"]["C"] = {"result": "passed", "processing_outcome": "StaleResult",
                            "update_affected_rows": processing["affectedRows"], "operator_called": False,
                            "row_and_journal_unchanged": True, "terminal_entries": 1, "campaign": "Completed"}
    report.pop("current_case")
    print("PASS C: stale lease rejected before operator call, row and journal unchanged, campaign Completed", flush=True)


def run_d(stand, report):
    control = stand.output / "control"
    # Имена папок совпадают с именами сценариев: отметки пишет /control/<scenario>.
    original_folder = control / "late-success"
    successor_folder = control / "stale-rejection"
    for folder in (original_folder, successor_folder):
        folder.mkdir()
        (folder / "allow-attempt-1").touch()

    report["current_case"] = "D"
    campaign_id = new_campaign(stand, "SM-6 D late success", "Late success after worker change")
    original_worker = stand.start_probe("late-success", "-d")
    accepted = marker(original_folder, 1, "finished")
    held = snapshot(stand, campaign_id, original_folder, "result-held")
    delivery_id = delivery(held)["id"]
    check_attempt(accepted, delivery_id, 1, "accepted")
    check_active_lease(held, original_worker)

    # Закрепление истекает, пока подтверждённый ответ удерживается; восстановление учитывает неопределённость.
    def recovered():
        state = stand.snapshot(campaign_id)
        row = delivery(state)
        return state if row["delivery_status"] == WAITING and row["unknown_count"] == 1 else None

    recovered_state = wait_for(recovered, "D: recovery while the accepted response is held", timeout=60)
    save(original_folder / "recovered.json", recovered_state)

    successor = stand.start_probe("stale-rejection", "-d")
    rejected = marker(successor_folder, 1, "finished")
    check_attempt(rejected, delivery_id, 1, "SimulatedOperatorRejected")
    before_late = snapshot(stand, campaign_id, successor_folder, "recaptured-before-late")
    check_active_lease(before_late, successor)
    require(delivery(before_late)["attempt_count"] == 2, "Successor did not register the next attempt")

    # Подтверждённый успех первой попытки применяется без действующего закрепления.
    (original_folder / "allow-late-result").touch()

    def sent():
        state = stand.snapshot(campaign_id)
        return state if delivery(state)["delivery_status"] == SENT else None

    after_late = wait_for(sent, "D: late success applied Sent", timeout=60)
    save(successor_folder / "after-late.json", after_late)
    late_row = delivery(after_late)
    require(late_row["attempt_count"] == 2 and late_row["unknown_count"] == 1 and late_row["outcome_count"] == 1,
            "Late success doubled counters")
    terminal = [row for row in after_late["journal"] if row["new_status"] == SENT]
    require(len(terminal) == 1 and terminal[0]["attempt_no"] == 1
            and terminal[0]["worker_id"] == original_worker
            and terminal[0]["previous_status"] == IN_PROGRESS,
            "Late success did not belong to the registered first attempt")

    # Устаревший отказ второй попытки не понижает Sent.
    (successor_folder / "allow-result").touch()
    time.sleep(3)
    after_rejection = snapshot(stand, campaign_id, successor_folder, "after-stale-rejection")
    require(delivery(after_rejection)["delivery_status"] == SENT, "Stale rejection downgraded Sent")
    require(delivery(after_rejection)["outcome_count"] == 1, "Stale rejection doubled outcome counters")

    def completed():
        state = stand.snapshot(campaign_id)
        return state if state["campaign_status"] == COMPLETED else None

    final = wait_for(completed, "D: campaign completion", timeout=60)
    save(successor_folder / "final.json", final)
    stand.command(["docker", "stop", "--time", "10", original_worker])
    stand.command(["docker", "stop", "--time", "10", successor])
    require(journal_gaps(stand, campaign_id) == {"gap_deliveries": 0, "missing_transitions": 0},
            "Journal gaps after late success")
    check_transition_numbers(final)
    report["cases"]["D"] = {"result": "passed", "late_attempt": 1, "successor_attempt": 2,
                            "stale_rejection_downgraded": False, "terminal": "Sent", "campaign": "Completed",
                            "campaign_id": str(campaign_id), "delivery_id": str(delivery_id)}
    report.pop("current_case")
    print("PASS D: late success applied for attempt 1, stale rejection did not downgrade Sent", flush=True)


def run_e(stand, report):
    folder = stand.output / "control" / "journal-failure"
    folder.mkdir()
    (folder / "allow-attempt-1").touch()

    report["current_case"] = "E"
    campaign_id = new_campaign(stand, "SM-6 E journal failure", "Journal failure after Sent")
    stand.sql("""
        CREATE FUNCTION sm6_fail_terminal_journal() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN IF NEW.new_status IN (2, -1) THEN RAISE EXCEPTION 'injected_terminal_journal_failure'; END IF; RETURN NEW; END $$;
        CREATE TRIGGER sm6_fail_terminal_journal BEFORE INSERT ON delivery_status_journal
        FOR EACH ROW EXECUTE FUNCTION sm6_fail_terminal_journal();
    """)
    worker = stand.start_probe("journal-failure", "-d")
    check_attempt(marker(folder, 1, "finished"), delivery(captured := stand.snapshot(campaign_id))["id"], 1, "accepted")
    delivery_id = delivery(captured)["id"]

    def sent():
        state = stand.snapshot(campaign_id)
        return state if delivery(state)["delivery_status"] == SENT and state["campaign_status"] == COMPLETED else None

    final = wait_for(sent, "E: Sent preserved despite journal failure", timeout=60)
    save(folder / "final.json", final)
    require(not any(row["new_status"] == SENT for row in final["journal"]),
            "Terminal journal entry written despite the injected failure")
    gaps = journal_gaps(stand, campaign_id)
    require(gaps == {"gap_deliveries": 1, "missing_transitions": 1}, f"Journal gap not visible: {gaps}")
    stand.sql("DROP TRIGGER sm6_fail_terminal_journal ON delivery_status_journal; DROP FUNCTION sm6_fail_terminal_journal();")
    stand.command(["docker", "stop", "--time", "10", worker])
    row = delivery(final)
    require(row["attempt_count"] == 1 and row["unknown_count"] == 0 and row["outcome_count"] == 1,
            "Unexpected counters after journal failure")
    report["cases"]["E"] = {"result": "passed", "terminal": "Sent", "journal_gap": gaps,
                            "operator_calls": 1, "campaign": "Completed"}
    report.pop("current_case")
    print("PASS E: journal failure preserved Sent, gap visible, no new operator call", flush=True)


def run_f(stand, report):
    # Диагностика выявляет первый, промежуточный и последний пропуски на реальном журнале сценария D.
    campaign_id = report["cases"]["D"]["campaign_id"]
    delivery_id = report["cases"]["D"]["delivery_id"]
    report["current_case"] = "F"
    folder = stand.output / "control" / "journal-gaps"
    folder.mkdir()

    def gaps():
        return journal_gaps(stand, campaign_id)

    require(gaps() == {"gap_deliveries": 0, "missing_transitions": 0}, "Unexpected gaps before detection check")
    numbers = sorted(row["transition_no"] for row in stand.snapshot(campaign_id)["journal"])
    require(len(numbers) >= 4, "Detection check needs at least four journal transitions")
    stand.sql(f"DELETE FROM delivery_status_journal WHERE delivery_id = '{delivery_id}' AND transition_no = {numbers[1]}")
    require(gaps() == {"gap_deliveries": 1, "missing_transitions": 1}, "Middle journal gap not visible")
    stand.sql(f"DELETE FROM delivery_status_journal WHERE delivery_id = '{delivery_id}' AND transition_no = {numbers[0]}")
    require(gaps() == {"gap_deliveries": 1, "missing_transitions": 2}, "First journal gap not visible")
    stand.sql(f"DELETE FROM delivery_status_journal WHERE delivery_id = '{delivery_id}' AND transition_no = {numbers[-1]}")
    require(gaps() == {"gap_deliveries": 1, "missing_transitions": 3}, "Last journal gap not visible")
    row = delivery(stand.snapshot(campaign_id))
    require(row["delivery_status"] == SENT and row["outcome_count"] == 1, "Journal damage changed the delivery result")
    save(folder / "gaps.json", {"first": numbers[0], "middle": numbers[1], "last": numbers[-1], "gaps": gaps()})
    report["cases"]["F"] = {"result": "passed", "journal_mutated_for_detection_check": True,
                            "first_gap_visible": True, "middle_gap_visible": True, "last_gap_visible": True,
                            "terminal": "Sent"}
    report.pop("current_case")
    print("PASS F: first, middle and last journal gaps visible, Sent preserved", flush=True)


def run_cases(stand, report):
    run_b_c(stand, report)
    run_d(stand, report)
    run_e(stand, report)
    run_f(stand, report)
    report.update(false_sent=0, false_failed=0)


if __name__ == "__main__":
    run_stand("sm6-bc", run_cases)
