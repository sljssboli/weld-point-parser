import os
import csv
import sys
from jbi_parser import JbiParser


def find_robot_folders(project_root):
    """递归查找工程目录中包含MAIN.JBI的机器人程序目录。"""
    robot_folders = []
    for dirpath, _, filenames in os.walk(project_root):
        if any(filename.upper() == "MAIN.JBI" for filename in filenames):
            robot_folders.append(dirpath)
    return sorted(robot_folders, key=str.casefold)


def select_project_root(script_dir):
    """允许指定包含多台机器人目录的工程根目录。"""
    robot_root = os.path.join(script_dir, "Robot")
    default_root = robot_root if os.path.isdir(robot_root) else script_dir
    selected_root = input(
        "请输入机器人工程根目录（可包含多台机器人目录），"
        f"直接回车使用默认目录 [{default_root}]："
    ).strip().strip('"')
    project_root = os.path.abspath(
        os.path.expanduser(selected_root or default_root)
    )
    if not os.path.isdir(project_root):
        raise NotADirectoryError(f"机器人工程目录不存在：{project_root}")
    robot_folders = find_robot_folders(project_root)
    if not robot_folders:
        raise FileNotFoundError(
            f"该目录及其子目录中没有找到包含MAIN.JBI的机器人程序：{project_root}"
        )
    return project_root, robot_folders


def trace_weld_jobs(root_path, parser, robot_name):
    """从MAIN开始，按每条CALL路径追踪含焊点指令的程序。"""
    results = []

    def walk(job_name, call_path, case_path, main_case, ancestors):
        full_path = os.path.join(root_path, job_name)
        key = os.path.normcase(os.path.abspath(full_path))
        if key in ancestors:
            return
        if not os.path.isfile(full_path):
            print(f"警告：调用的JBI文件不存在，跳过：{full_path}")
            return

        lines = parser.read_jbi_lines(full_path)
        spot_count = parser.count_spot(lines)
        if spot_count:
            results.append({
                "机器人": robot_name,
                "MAIN_CASE": main_case or "",
                "CASE判断路径": " -> ".join(case_path),
                "程序调用链路": " -> ".join(call_path),
                "焊接JBI程序名": os.path.basename(full_path),
                "SVSPOTMOV焊点数量": spot_count,
                "文件路径": full_path
            })

        next_ancestors = ancestors | {key}
        for call in parser.extract_calls_with_case(lines):
            next_main_case = main_case
            next_case_path = case_path
            if call["case"] is not None:
                branch = (
                    f"{os.path.basename(full_path)} "
                    f"{call['switch']} CASE {call['case']}"
                )
                next_case_path = case_path + [branch]
                if os.path.basename(full_path).upper() == "MAIN.JBI":
                    next_main_case = call["case"]
            walk(
                call["name"],
                call_path + [call["name"]],
                next_case_path,
                next_main_case,
                next_ancestors
            )

    walk("MAIN.JBI", ["MAIN.JBI"], [], "", set())
    return results


def export_csv(result_list, out_file="robot_jbi_report.csv"):
    headers = [
        "机器人",
        "MAIN_CASE",
        "CASE判断路径",
        "程序调用链路",
        "焊接JBI程序名",
        "SVSPOTMOV焊点数量",
        "文件路径"
    ]
    with open(out_file, "w", newline="", encoding="utf-8-sig") as f:
        writer = csv.DictWriter(f, fieldnames=headers)
        writer.writeheader()
        for row in result_list:
            writer.writerow(row)
    print(f"\n报表输出完成：{out_file}")


def main():
    app_path = sys.executable if getattr(sys, "frozen", False) else __file__
    script_dir = os.path.dirname(os.path.abspath(app_path))
    project_root, robot_folders = select_project_root(script_dir)
    parser = JbiParser()
    print(f"机器人工程目录：{project_root}")
    print(f"发现机器人数量：{len(robot_folders)}")
    all_report = []
    for robot_folder in robot_folders:
        robot_name = os.path.relpath(robot_folder, project_root)
        if robot_name == ".":
            robot_name = os.path.basename(robot_folder)
        print(f"正在分析机器人：{robot_name}（{robot_folder}）")
        all_report.extend(
            trace_weld_jobs(robot_folder, parser, robot_name)
        )
    print(f"从MAIN实际调用路径追踪到焊接程序：{len(all_report)} 条")

    report_file = os.path.join(script_dir, "all_robot_call_route_report.csv")
    export_csv(all_report, report_file)
    print(
        "报表中的CASE为程序内配置分支；主CASE 1、2、3的CALL在MAIN.JBI中"
        "以COMM注释，不作为有效调用统计。"
    )


if __name__ == "__main__":
    main()
