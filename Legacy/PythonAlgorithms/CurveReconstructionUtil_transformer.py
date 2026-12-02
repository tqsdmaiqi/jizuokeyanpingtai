"""Transformer 测井曲线重构算法。

用途：使用序列模型从多条测井曲线预测目标曲线。
类型：测井曲线重构 / 深度学习回归。
核心模型：PyTorch Transformer Encoder。
输出：按深度对齐的预测曲线。
"""

import pandas as pd

from sklearn.preprocessing import MinMaxScaler
from sklearn.neighbors import KNeighborsRegressor
import time
from sklearn.metrics import r2_score
import numpy as np
import torch
from torch import nn


class TimeSeriesTransformer_ekan(nn.Module):
    def __init__(self, input_dim, num_heads, num_layers, num_outputs, hidden_space, dropout_rate):
        super().__init__()
        self.input_projection = nn.Linear(input_dim, hidden_space)
        encoder_layer = nn.TransformerEncoderLayer(
            d_model=hidden_space,
            nhead=num_heads,
            dim_feedforward=hidden_space * 2,
            dropout=dropout_rate,
            batch_first=True,
        )
        self.encoder = nn.TransformerEncoder(encoder_layer, num_layers=num_layers)
        self.output_projection = nn.Linear(hidden_space, num_outputs)

    def forward(self, x):
        encoded = self.encoder(self.input_projection(x))
        return self.output_projection(encoded[:, -1, :])

class CurveReconstructionUtil(object):
    def __init__(self):
        self.window_size=10
        self.hidden_space=180
        self.dropout=0.1
        self.num_heads=3
        self.n_layers=2
        self.num_epochs=3

    # 训练并验证
    def trainAndValidate(self,train_data_list,validation_data,feature_columns=None,target_column=None,depth_values=None):
        # 将训练数据和验证数据统一归一化，做一个统一的归一化值
        if len(train_data_list) == 0:
            raise ValueError("train_data_list 不能为空。")

        validation_df = validation_data if isinstance(validation_data, pd.DataFrame) else pd.DataFrame(validation_data)
        train_df = pd.concat(train_data_list, ignore_index=True)

        feature_columns = list(feature_columns or train_df.columns[:-1])
        target_column = target_column or train_df.columns[-1]
        features=train_df[feature_columns]
        feature_scaler = MinMaxScaler(feature_range=(-1,1))
        features_scaled=feature_scaler.fit_transform(features)

        labels=pd.DataFrame(train_df[target_column])
        target_scaler = MinMaxScaler(feature_range=(-1,1))
        target_scaled=target_scaler.fit_transform(labels)

        validation_df = validation_data if isinstance(validation_data, pd.DataFrame) else pd.DataFrame(validation_data, columns=feature_columns)
        prediction_data_scaled=feature_scaler.transform(validation_df[feature_columns])

        x_train, y_train, x_val, y_val, x_test, y_test, y_combined =self.split_data(features_scaled, target_scaled, self.window_size)

        data=[]
        # 迭代数据，根据 lookback 参数生成输入序列
        # lookback 参数定义了要回溯的时间步长
        for index in range(len(prediction_data_scaled) - self.window_size):
            # 从原始数据中截取从当前索引开始的 lookback 长度的数据

            data.append(prediction_data_scaled[index: index + self.window_size])

        # 将列表转换为 numpy 数组
        data = np.array(data)
        if data.size == 0:
            return pd.DataFrame(columns=["depth", "value"])

        x_train = torch.from_numpy(x_train).type(torch.Tensor)
        x_test = torch.from_numpy(x_test).type(torch.Tensor)
        y_train = torch.from_numpy(y_train).type(torch.Tensor)
        y_test = torch.from_numpy(y_test).type(torch.Tensor)
        x_val = torch.from_numpy(x_val).type(torch.Tensor)
        y_val = torch.from_numpy(y_val).type(torch.Tensor)
        prediction_data_tensor=torch.from_numpy(data).type(torch.Tensor)

        model = TimeSeriesTransformer_ekan(input_dim=features_scaled.shape[1], num_heads=self.num_heads,
                                           num_layers=self.n_layers, num_outputs=target_scaled.shape[1],
                                           hidden_space=self.hidden_space, dropout_rate=self.dropout)

        ## 损失设定
        criterion = torch.nn.MSELoss()

        # criterion = torch.nn.RMSELoss()
        optimiser = torch.optim.Adam(model.parameters(), lr=0.001)

        ## 统计MSE均方误差和R2决定系数
        MSE_hist = np.zeros(self.num_epochs)
        # = np.zeros(self.num_epochs)
        R2_hist = np.zeros(self.num_epochs)

        val_MSE_hist = np.zeros(self.num_epochs)  # 这里应该是验证集的 MSE 记录
        val_R2_hist = np.zeros(self.num_epochs)  # 这里应该是验证集的 R2 记录

        ##开始时间统计和结果保存
        start_time = time.time()
        result = []

        ##循环训练
        for t in range(self.num_epochs):
            model.train()  # 进入训练模式
            y_train_pred = model(x_train)
            ##损失计算
            loss = criterion(y_train_pred, y_train)

            ##R2计算
            R2 = r2_score(y_train.detach().numpy(), y_train_pred.detach().numpy())

            print("Epoch ", t, "MSE: ", loss.item(), 'R2', R2)

            # 统计每个时间步的损失和R2指标
            MSE_hist[t] = loss.item()
            if R2 < 0:
                R2 = 0
            R2_hist[t] = R2
            optimiser.zero_grad()
            loss.backward()
            optimiser.step()

            model.eval()  # 切换到评估模式
            with torch.no_grad():
                y_val_pred = model(x_val)
                val_loss = criterion(y_val_pred, y_val)
                val_R2 = r2_score(y_val.detach().numpy(), y_val_pred.detach().numpy())
                val_MSE_hist[t] = val_loss.item()
                val_R2_hist[t] = max(val_R2, 0)  # 确保 R2 不小于 0

        training_time = time.time() - start_time
        print("Training time: {}".format(training_time))

        # 使用测试集预测（测试集无 Y 值）
        with torch.no_grad():
            result=model(prediction_data_tensor)
            predict_result=target_scaler.inverse_transform(result.detach().numpy())
            if depth_values is None:
                output_depth = np.arange(len(predict_result), dtype=int)
            else:
                output_depth = pd.Series(depth_values).iloc[self.window_size:].reset_index(drop=True)
            df = pd.DataFrame({'depth': output_depth, 'value': predict_result.flatten()})
            return df

    def split_data(self,feature, target, window_size):
        # 转换为numpy数组
        data_raw = feature
        target_raw = target
        data = []
        target = []

        # 迭代数据，根据 lookback 参数生成输入序列
        # lookback 参数定义了要回溯的时间步长
        for index in range(len(data_raw) - window_size):
            # 从原始数据中截取从当前索引开始的 lookback 长度的数据

            data.append(data_raw[index: index + window_size])
            target.append(target_raw[index + window_size])

        # 将列表转换为 numpy 数组
        data = np.array(data)
        target = np.array(target)
        if data.size == 0:
            raise ValueError("样本数量不足，无法按照当前 window_size 构造训练序列。")
        # 计算测试集的大小，这里取数据总量的 20%
        total_samples = data.shape[0]
        test_set_size = int(np.round(0.2 * total_samples))  # 测试集的大小
        val_set_size = int(np.round(0.15 * total_samples))  # 验证集的大小
        train_set_size = total_samples - test_set_size - val_set_size  # 训练集的大小
        if train_set_size <= 0:
            raise ValueError("训练样本数量不足，无法划分训练集。")

        # 分割数据为训练集和测试集
        # x_train 和 x_test 包含除了最后一列外的所有数据
        # y_train 和 y_test 包含最后一列数据
        x_train = data[:train_set_size]
        y_train = target[:train_set_size]
        x_val = data[train_set_size:train_set_size + val_set_size]
        y_val = target[train_set_size:train_set_size + val_set_size]
        x_test = data[train_set_size + val_set_size:]
        y_test = target[train_set_size + val_set_size:]
        if len(x_val) == 0:
            x_val = x_train
            y_val = y_train
        if len(x_test) == 0:
            x_test = x_val
            y_test = y_val
        # 将训练集和验证集合并，便于处理空值
        x_combined = np.concatenate([x_train, x_val], axis=0)
        y_combined = np.concatenate([y_train, y_val], axis=0)

        mask = np.isnan(y_combined)

        # 选择没有缺失值的行用于训练 KNN 模型
        x_filled = x_combined[~mask.any(axis=1)]  # 特征值没有缺失的行
        y_filled = y_combined[~mask.any(axis=1)]  # 对应目标值

        # 选择目标值有缺失的行
        x_missing = x_combined[mask.any(axis=1)]

        # 用 KNeighborsRegressor 对目标值进行预测
        if len(x_missing) > 0 and len(x_filled) > 0:
            n_neighbors = min(3, len(x_filled))
            knn_regressor = KNeighborsRegressor(n_neighbors=n_neighbors, weights="uniform")
            knn_regressor.fit(x_filled.reshape(len(x_filled), -1), y_filled.ravel())  # 拟合非缺失数据

            y_missing_pred = knn_regressor.predict(x_missing.reshape(len(x_missing), -1))  # 预测缺失值

            # 用预测结果填补缺失值
            y_combined[mask.any(axis=1)] = y_missing_pred.reshape(-1, 1)

            # 分割补全后的训练集和验证集
            y_train = y_combined[:train_set_size]
            y_val = y_combined[train_set_size:train_set_size + val_set_size]
        else:
            y_train = y_combined[:train_set_size]
            y_val = y_combined[train_set_size:train_set_size + val_set_size]

        # 返回分割后的训练数据和测试数据
        return [x_train, y_train, x_val, y_val, x_test, y_test, y_combined]


