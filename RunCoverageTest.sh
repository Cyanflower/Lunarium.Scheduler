#!/bin/bash

set -e

HTML=false
INCLUDE_SLOW=false
for arg in "$@"; do
  [[ "$arg" == "--html" ]] && HTML=true
  [[ "$arg" == "--include-slow" ]] && INCLUDE_SLOW=true
done

echo "🧹 清空旧数据..."
rm -rf ./TestResults/*

echo "🧪 运行测试并收集覆盖率..."
if [ "$INCLUDE_SLOW" = true ]; then
  dotnet test Lunarium.Scheduler.slnx --collect:"XPlat Code Coverage" --results-directory ./TestResults
else
  dotnet test Lunarium.Scheduler.slnx --filter "Category!=Slow" --collect:"XPlat Code Coverage" --results-directory ./TestResults
fi

if command -v reportgenerator >/dev/null 2>&1; then
  echo "📊 生成覆盖率报告..."
  if [ "$HTML" = true ]; then
    rm -rf ./CoverageReport/html/*
    reportgenerator \
      -reports:"./TestResults/**/coverage.cobertura.xml" \
      -targetdir:"./CoverageReport/html" \
      -reporttypes:Html \
      -filefilters:"-*.g.cs"
    echo ""
    echo "✅ 完成！HTML 报告位于 ./CoverageReport/html/index.html"
  else
    rm -f ./CoverageReport/Summary.txt
    reportgenerator \
      -reports:"./TestResults/**/coverage.cobertura.xml" \
      -targetdir:"./CoverageReport" \
      -reporttypes:TextSummary \
      -filefilters:"-*.g.cs"
    echo ""
    echo "✅ 完成！报告位于 ./CoverageReport/"
    echo "   汇总：./CoverageReport/Summary.txt"
  fi
else
  rm -f ./CoverageReport/Summary.txt
  echo "ℹ️ 未检测到 reportgenerator，将由 scripts/analyze_uncovered.py 生成文本汇总报告。"
fi

echo "🔍 正在分析未覆盖的代码行与分支..."
if [ -f "./scripts/analyze_uncovered.py" ]; then
  python3 scripts/analyze_uncovered.py
  echo "📄 未覆盖明细：./CoverageReport/UncoveredLines.txt"
else
  echo "⚠️ 警告：未找到脚本 scripts/analyze_uncovered.py，跳过分析。"
fi
